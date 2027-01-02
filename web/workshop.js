"use strict";
// The browser paints the retained HUD geometry locally. Draggable buttons
// above the canvas share its DIP boundaries and survive live sample changes.
const styles={number:'只看数值',label:'名称与数值',spark:'走势',stack:'附加读数',gauge:'分度尺',badge:'状态标记'};
let dragging=-1,previewFrame=0;
function geometryFor(p,monitor=config.monitor){
  const n=p.slots.length,weights=p.slots.map(w=>Math.max(80,Math.min(320,Math.floor(w.width)||80)));
  const total=weights.reduce((a,b)=>a+b,0);
  const maximum=model.desktopWidths[monitor]||model.desktopWidths[0]||1920;
  const width=Math.max(1,Math.min(total,maximum,Math.max(920,n*82)));
  const baseline=Math.min(68,Math.floor(width/n));
  const extra=width-baseline*n,budget=Math.max(1,total-68*n);
  let x=0,weight=0;
  const slots=weights.map((w,i)=>{
    const left=x;weight+=w-68;
    x=i===n-1?width:(i+1)*baseline+Math.floor(weight*extra/budget);
    return {x:left,width:x-left};
  });
  return {width,slots};
}
function hudColors(p,id=themeId(p.theme)){
  const colors={...model.themes[id]};
  if(id===themeId(p.theme))for(const k of ['opacity','cut','refraction'])if(p[k]>=0)colors[k]=p[k];
  colors.opacity=Math.max(model.sample.remote ? .95 : .18,colors.opacity);
  colors.cut=Math.min(24,colors.cut);
  colors.light=id==='porcelain-light';
  return colors;
}
// The Windows HUD snaps to physical pixels with round-to-nearest-even.
// At 125% its 26 DIP height occupies 32, not 33 physical rows.
function roundEven(n){
  const floor=Math.floor(n);
  return n-floor===.5?floor+floor%2:Math.round(n);
}
function hudCanvas(canvas,w,h,scale){
  const width=Math.max(1,roundEven(w*scale)),height=Math.max(1,roundEven(h*scale));
  if(canvas.width!==width)canvas.width=width;
  if(canvas.height!==height)canvas.height=height;
  if(canvas.isConnected){
    canvas.style.width=(width/scale)+'px';
    canvas.style.height=(height/scale)+'px';
    canvas.style.imageRendering='auto';
  }
  const c=canvas.getContext('2d');
  c.setTransform(scale,0,0,scale,0,0);
  c.clearRect(0,0,width/scale,height/scale);
  return c;
}
function hudBox(c,x,y,w,h,fill,alpha=1){
  c.fillStyle=fill;c.globalAlpha=alpha;c.fillRect(x,y,w,h);c.globalAlpha=1;
}
function hudDot(c,x,y,r,fill){
  c.fillStyle=fill;c.beginPath();c.arc(x,y,r,0,Math.PI*2);c.fill();
}
function surface(c,w,h,t,scale){
  const pixel=1/scale,r=Math.min(roundEven(t.cut*scale)/scale,w/2,h/2);
  c.save();
  c.beginPath();c.roundRect(0,0,w,h,r);c.fillStyle=t.base;c.globalAlpha=t.opacity;c.fill();
  c.beginPath();c.roundRect(pixel/2,pixel/2,w-pixel,h-pixel,Math.max(0,r-pixel/2));
  c.strokeStyle=t.secondary;c.lineWidth=pixel;c.globalAlpha=t.opacity*t.refraction*(t.light ? .36 : .27);c.stroke();
  c.restore();
}
const hudMarkPath='M2 14H7L11 4H15L19 20L23 12H24';
const hudMark=new Path2D(hudMarkPath);
function registerMark(c,x,cy,k,color){
  c.save();c.translate(x,cy-12*k);c.scale(k,k);
  c.lineWidth=2.8;c.lineJoin=c.lineCap='round';c.strokeStyle=color;c.stroke(hudMark);
  hudDot(c,29,12,2.45,color);c.restore();
}
const themeDetails={
  'obsidian-glass':'蓝黑底，玫红与浅蓝',
  'porcelain-light':'灰白底，莓红与深海蓝',
  'tactical-oled':'纯黑底，麦黄与灰蓝'
};
function themeSample(t){
  return '<svg class="theme-sample" width="32" height="24" aria-hidden="true" viewBox="-4 -3 40 30">'+
    '<rect x="-4" y="-3" width="40" height="30" fill="'+t.base+'"/>'+
    '<path d="'+hudMarkPath+'" fill="none" stroke="'+t.accent+'" stroke-width="2.8" stroke-linejoin="round" stroke-linecap="round"/>'+
    '<circle cx="29" cy="12" r="2.45" fill="'+t.rail+'"/></svg>';
}
const hudHan='"Noto Sans SC","Microsoft YaHei UI",sans-serif',hudFigures='"Bahnschrift","Franklin Gothic Medium",'+hudHan;
const hudFaces={
  heading:'500 11.5px '+hudHan,narrow:'500 10.5px '+hudHan,detail:'400 11.5px '+hudHan,
  body:'400 13px '+hudHan,title:'600 14px '+hudHan,header:'600 19px '+hudHan,
  caption:'500 12px "Segoe UI",'+hudHan,unit:'400 11.5px "Segoe UI",'+hudHan,
  value:'500 18px '+hudFigures,compact:'500 14.5px '+hudFigures,pill:'500 15px '+hudFigures,
  pillSmall:'500 12px '+hudFigures,pillTiny:'500 10.5px '+hudFigures,
  pillUnit:'500 10px "Segoe UI",'+hudHan,big:'500 23px '+hudFigures
};
function hudMeasure(c,face,text){
  c.font=hudFaces[face];
  return c.measureText(text).width;
}
function put(c,face,text,x,y,room,color,right=false){
  if(!text||room<3)return 0;
  c.font=hudFaces[face];c.fillStyle=color;c.textBaseline='alphabetic';
  let m=c.measureText(text);
  if(m.width>room){
    const a=Array.from(text).slice(0,256);
    while(a.length&&c.measureText(a.join('')+'…').width>room)a.pop();
    text=a.join('')+'…';m=c.measureText(text);
    if(m.width>room)return 0;
  }
  const k=c.getTransform().a;
  // Use the same reference for every digit to avoid vertical jitter as
  // values change from e.g. 11.1 to 39.7.
  const ref=/^[\d.\-+:]+$/.test(text)?c.measureText('08'):m;
  const baseline=roundEven((y+(ref.actualBoundingBoxAscent-ref.actualBoundingBoxDescent)/2)*k)/k;
  c.fillText(text,right?x+room-m.width:x,baseline);return m.width;
}
function dial(c,x,y,w,pct,color,t,k){
  if(!finite(pct)||w<22)return;
  const pixel=1/k,end=roundEven((x+w)*k),divisions=w<42?4:10;
  const left=roundEven(x*k),row=Math.floor(y*k),at=roundEven(left+(end-left)*Math.min(100,Math.max(0,pct))*.01);
  hudBox(c,left/k,row/k,(end-left+1)/k,pixel,t.secondary,.34);
  hudBox(c,left/k,row/k,(at-left)/k,pixel,color,.87);
  for(let i=0;i<=divisions;i++){
    const major=i%(divisions/2)===0,pos=roundEven(left+(end-left)*i/divisions),length=major?roundEven(2.2*k):1;
    hudBox(c,pos/k,(row-length)/k,pixel,length/k,pos<=at?color:t.secondary,major ? .7 : .45);
  }
  hudBox(c,(at-.5)/k,row/k-3,2*pixel,4.4,color);
}
function alertTone(t,level,idle){
  if(!level)return idle;
  return level>=3?t.critical:t.light?'#964400':'#ffcd62';
}
function hudState(){
  const s=model.sample;
  return !connected?'连接中断':!model.tick?'等待采样':s.time>0&&Date.now()-s.time>10000?'采样中断':'';
}
function hudMemoryNotice(s,state){
  if(state||s.severity!==3||s.warning!=='内存告急'||s.brainAlert>s.severity)return null;
  // Match the exact native label, also for sub-MiB values.
  const parts=s.capsuleMemory;
  if(hasOwn(s,'capsuleMemory'))
    return Array.isArray(parts)&&parts.length===3&&parts.every(x=>typeof x==='string'&&x.length>0)?parts:null;
  // Standalone Studio fixtures and earlier feeds provide only the readings.
  const space=(label,gib)=>{
    const mib=gib*1024;
    if(mib<1)return [label,'<1','MiB'];
    if(mib<9999.5)return [label,String(Math.round(mib)),'MiB'];
    return gib*10<2147483647?[label,String(Math.round(gib*10)/10),'GiB']:null;
  };
  const valid=finite(s.limit)&&s.limit>0&&finite(s.committed)&&s.committed>=0&&s.committed<=s.limit;
  if(valid&&(s.limit-s.committed<=.5||s.committed/s.limit>=.97))return space('可提交',s.limit-s.committed);
  if(finite(s.available)&&s.available>=0&&s.available<=.35)return space('物理可用',s.available);
  if(!valid&&finite(s.commit)&&s.commit>=97&&s.commit<=100)return ['已提交',String(Math.floor(s.commit)),'%'];
  return null;
}
function paintMemoryNotice(c,t,parts,w,y,signal){
  const [label,value,unit]=parts,left=34,right=w-28,room=right-left;
  for(const [title,figures,suffix,gap] of [['body','value','caption',3.5],['heading','compact','unit',3.5],['narrow','narrow','narrow',2]]){
    const a=hudMeasure(c,title,label),b=hudMeasure(c,figures,value),u=hudMeasure(c,suffix,unit);
    if(a+b+u+2*gap>room)continue;
    put(c,title,label,left,y,a,signal);
    put(c,figures,value,left+a+gap,y-.5,room-a-u-2*gap,t.primary,true);
    put(c,suffix,unit,right-u,y+.5,u,t.secondary);
    return;
  }
  put(c,'narrow','内存告急',left,y,room,signal);
}
// Only the short labels supported by Profile.PillLabel fit a 65 DIP column.
// Keep the choices available when a device is temporarily disconnected.
const pillGroups=[
  ['处理器与显卡',[
    ['cpu','CPU 负载','CPU'],['gpu','GPU 负载','GPU'],['cpuTemp','CPU 温度','CPU'],
    ['gpuTemp','GPU 温度','GPU'],['cpuPower','CPU 功耗','CPU'],['gpuPower','GPU 功耗','GPU']
  ]],
  ['内存与显存',[
    ['memory','物理内存','内存'],['commit','内存提交','提交'],['available','可用内存','可用'],['vram','显存占用','显存']
  ]],
  ['前台帧表现',[['fps','前台帧率','FPS'],['low','1% Low','1%L'],['p99','前台 P99','P99']]],
  ['网络',[
    ['down','下载速度','↓'],['up','上传速度','↑'],['ping','线路 A 延迟','A'],['proxyPing','线路 B 延迟','B']
  ]],
  ['设备与时间',[['battery','无线电量','电量'],['audio','输出音量','音量'],['clock','本机时间','时钟']]]
];
const pillMetrics=Object.fromEntries(pillGroups.flatMap(([,rows])=>rows.map(([id,name,short])=>[id,{name,short}])));
function pillName(id){return pillMetrics[id]?.name||id}
// Mirror Shell.ReadPill. The dial follows the rounded value that is actually
// drawn. It disappears for rates, clocks, missing samples and unknown totals.
function pillReading(id,s=model.sample){
  const name=pillMetrics[id]?.short||'—';
  const missing={name,value:'—',unit:'',pct:null};
  if(id==='clock')return finite(s.time)&&s.time>0&&s.time<=253402300799999?
    {...missing,value:clock(s.time).slice(0,5)}:missing;
  if(model.frameFields.includes(id)&&!hasHudFrames(s))return missing;
  let v=s[hudAlias[id]||id],u=id==='fps'?'':labels[id]?.split('|')[1]||'',max=model.maximum[id];
  if(!finite(v)||v<0&&u!=='°C'||v< -273.15)return missing;
  if(u==='%'){
    const pct=roundEven(Math.min(100,v));
    return {name,value:String(pct),unit:u,pct};
  }
  if(id==='available'||id==='vram'){
    max=id==='available'?s.total:s.vramTotal;
    if(v<1){v*=1024;max*=1024;u='MiB'}
    else if(v>=1024){v/=1024;max/=1024;u='TiB'}
  }else if(id==='down'||id==='up'){
    max=0;
    for(const next of ['MiB/s','GiB/s','TiB/s']){
      if(v<1024)break;
      v/=1024;u=next;
    }
  }
  const decimal=v<100&&['GiB','TiB','MiB/s','GiB/s','TiB/s','ms'].includes(u);
  const dial=finite(max)&&max>0;
  if(v>9999)return {name,value:'>9999',unit:u,pct:dial?100:null};
  if(v>0&&v<(decimal ? .1 : 1))return {name,value:decimal?'<0.1':'<1',unit:u,pct:dial?0:null};
  const tenths=decimal?Math.floor(v*10+.5):Math.floor(v+.5)*10;
  const pct=dial?roundEven(Math.max(0,Math.min(100,tenths*10/max))):null;
  return {name,value:String(tenths/10),unit:u,pct};
}
function paintPillReading(c,d,x,y,room,color,t,k){
  const {name,value,unit,pct}=d;
  const mid=finite(pct)?y-1.5:y;
  // Fit the entire quantity including its unit. A clipped digit could make
  // an over-limit reading look entirely normal.
  if(value!=='—')for(const [title,face,suffix,gap] of [
    ['caption','pill','unit',2],['narrow','pillSmall','unit',2],['narrow','pillTiny','pillUnit',1.25]
  ]){
    const a=hudMeasure(c,title,name),u=hudMeasure(c,suffix,unit);
    const left=unit==='%'&&face==='pill'?Math.max(26,a):a+gap,avail=room-left-u-(u?gap:0);
    if(hudMeasure(c,face,value)>avail)continue;
    put(c,title,name,x,mid,a,color);
    put(c,face,value,x+left,mid-.3,avail,t.primary,true);
    if(u)put(c,suffix,unit,x+room-u,mid+.5,u,t.secondary);
    dial(c,x,y+8,room-1,pct,color,t,k);
    return true;
  }
  put(c,hudMeasure(c,'caption',name)<=26?'caption':'unit',name,x,y-1.5,26,t.secondary);
  put(c,'pill','—',x+24,y-1.5,room-24,t.secondary,true);
  return false;
}
function paintPill(c,t,state=hudState(),profile=config.profiles[page],dock=config.dock){
  const k=c.getTransform().a,w=roundEven(196*k)/k,y=roundEven(26*k)/k/2,s=model.sample;
  surface(c,w,2*y,{...t,cut:7},k);
  const level=state?2:Math.max(s.severity||0,s.brainAlert||0),signal=alertTone(t,level,t.accent);
  const memory=hudMemoryNotice(s,state);
  let description=state||memory?.join(' ').replace('<1','不足 1');
  registerMark(c,7,y,.68,signal);
  if(state)put(c,'body',state,36,y,w-65,signal);
  else if(memory)paintMemoryNotice(c,t,memory,w,y,signal);
  else{
    const room=(w-66)/2;
    const top=roundEven((y-6)*k);
    hudBox(c,roundEven((38+room)*k)/k,top/k,1/k,(roundEven((y+6)*k)-top)/k,t.secondary,.24);
    description=[profile.pillLeft,profile.pillRight].map((id,i)=>{
      const d=pillReading(id,s);
      const shown=paintPillReading(c,d,i?43+room:33,y,room,i?t.rail:t.accent,t,k);
      return pillName(id)+' '+(shown?d.value.replace('<','不足 ').replace('>','超过 ')+d.unit:'—');
    }).join('，');
    if(level)description+='，预警，'+guardReading(s);
  }
  if(level){
    hudBox(c,w-14,y-6,2,8,signal);hudDot(c,w-13,y+5,1.4,signal);
  }else{
    const sign=['bottom','taskbar'].includes(dock)?-1:1;
    c.strokeStyle=t.secondary;c.lineWidth=1.5;
    c.beginPath();c.moveTo(w-17,y-1.5*sign);c.lineTo(w-13,y+2*sign);c.lineTo(w-9,y-1.5*sign);c.stroke();
  }
  return '收起时，'+description;
}
function guardReading(s){
  if(s.severity>0&&s.severity>=(s.brainAlert||0))return s.warning?.trim()||'查看预警';
  if(s.brainAlert>0)return s.brainStatus?.trim()||'查看预警';
  if(s.pendingCount>0)return '恢复待查';
  if(s.paused)return '让路暂停';
  if(s.authority==='Blocked')return '只读保护';
  if(s.authority!=='Active')return s.brainStatus==='模拟观察'?'仅模拟':'只读';
  if(s.governorActive)return '后台限速';
  if(s.packingCount>0)return '正在让路';
  if(s.shieldedCount>0)return '内存保护';
  if(s.leases>0)return '已调整';
  return s.brainStatus==='温控只读'||s.thermalGrade>=2?s.brainStatus:'未调整';
}
const hudSecondary=new Set(['gpu','gpuTemp','gpuPower','gpuMHz','vram','vramTemp','nvDec','nvEnc',
  'commit','up','tunUp','proxyPing','p99','mediaP99','eCore']);
const hudAlias={audio:'volume',mic:'micMuted',vram:'vramUsed',topCpu:'topCpuPct',tun:'tunDown',limitMask:'gpuLimitMask'};
function hasHudFrames(s){
  return s.foregroundFrames&&s.frameCount>0&&!s.invalidContext&&model.aether?.currentFrames!==false;
}
function slotData(slot,w){
  // Read the live sample even while the charts display a paused or archived run.
  const s=model.sample,k=slot.id;
  const disk=i=>s['disk'+i+'Label']||'盘 '+i;
  const drives=[1,2].filter(i=>s.diskCount>0?i<=s.diskCount:
    s['disk'+i+'Name']||finite(s['disk'+i+'Temp'])||finite(s['disk'+i+'Ops']));
  const frameMissing=model.frameFields.includes(k)&&!hasHudFrames(s);
  const mediaMissing=(k==='mediaFps'||k==='mediaP99')&&!(s.mediaPresenterPid>0);
  const short=(str,n=12)=>str?.length>n?Array.from(str).slice(0,n).join('')+'…':str||'';
  let v=s[hudAlias[k]||k],name=labels[k]?.split('|')[0]||k,u=unit(k),sub='',compact='',level=0;
  if(k.startsWith('disk'))name=name.replace(/^盘 ([12])/,(_,i)=>disk(i));
  if(k==='drives')v=Math.max(...drives.map(i=>s['disk'+i+'Temp']).filter(finite));
  if(frameMissing||mediaMissing||['spikes','phiStutter'].includes(k)&&s.frameCount<10)v=null;
  const places=k==='phiStutter'?3:k==='dpc'?2:k==='cpuPower'||['GiB','ms','核','MiB/s'].includes(u)?1:0;
  let value=num(v,places);
  if(value==='0'&&v>0&&(k==='phiStutter'||k==='dpc'))value=k==='phiStutter'?'<0.001':'<0.01';
  const temp=(prefix,d)=>w>=72&&finite(d)?prefix+' '+num(d,0)+'°C':prefix;
  const speed=d=>d>=1024?num(d/1024,1)+' MiB/s':num(d,0)+' KiB/s';
  const mic=s.micMuted===1?'静音':s.micMuted===0?'未静音':'未知';
  switch(k){
    case 'guard':{
      name=s.sceneName||'状态';level=v=Math.max(s.severity||0,s.brainAlert||0);
      const memory=hudMemoryNotice(s,'');
      if(memory)return {name:memory[0],value:memory[1],unit:memory[2],level,values:[],pct:null,showBalance:true};
      value=guardReading(s);sub=level===0&&(s.packageVerified||s.thermalGrade>0)?'G'+s.thermalGrade:'';break;
    }
    case 'fps':
      name=frameMissing||w<64?'前台提交':s.frameSource?.trim()||'前台提交';
      sub=frameMissing?'':'1%  '+num(s.low,0)+' · '+num(s.hz,0)+' Hz';break;
    case 'cpu':name=temp('CPU',s.cpuTemp);sub='P '+num(s.pCore,0)+'  E '+num(s.eCore,0);break;
    case 'gpu':name=temp('GPU',s.gpuTemp);sub=num(s.gpuPower,0)+' W';break;
    case 'vram':name=temp('显存',s.vramTemp);sub='/ '+num(s.vramTotal,1)+' GiB';break;
    case 'memory':sub='提交 '+num(s.commit,0)+'%';break;
    case 'drives':{
      if(drives.length===1)name=disk(drives[0])+(s['disk'+drives[0]+'Label']?' 盘':'');
      if(drives.length===2){name=drives.map(disk).join(' · ');if(name.length>11)compact='盘 1 · 盘 2'}
      value=finite(v)?drives.map(i=>num(s['disk'+i+'Temp'],0)).join(' / '):'—';break;
    }
    case 'disk1Ops':case 'disk2Ops':if(w<64)name='盘'+k[4]+' IOPS';break;
    case 'audio':name=s.audioMuted===1?'输出静音':'输出音量';sub='麦克风 '+mic;break;
    case 'mic':value=mic;sub=short(s.audio);break;
    case 'clock':
      name=clock(s.time,true).slice(0,5).replace('/',' / ');value=clock(s.time).slice(0,w<78?5:8);
      sub='星期'+'日一二三四五六'[new Date(s.time).getDay()];break;
    case 'down':case 'up':case 'tun':case 'tunUp':
      if(v>=1024){value=num(v/1024,1);u='MiB/s'}
      sub=k==='down'?'↑ '+speed(s.up):k==='up'?'↓ '+speed(s.down):short(s.tun);
      break;
    case 'netTop':value=short((s.netTop||'—').split(/[\s·]/)[0],14);sub=short(s.netSource,18);break;
    case 'topCpu':sub=short(s.topCpu);break;
    case 'battery':name=w<64?'电量':s.charging?'充电中':short(s.batteryName,13)||'无线设备';break;
    case 'ping':sub='±'+num(s.jitter,1)+' · '+num(s.loss,0)+'%';break;
    case 'proxyPing':sub='±'+num(s.proxyJitter,1)+' · '+num(s.proxyLoss,0)+'%';break;
    case 'workers':sub=finite(s.workerCores)?s.workerCores.toFixed(1)+' 核':'— 核';break;
  }
  if(k==='cpu'||k==='cpuTemp')level=s.throttled||s.cpuTemp>=94?3:s.cpuTemp>=88?2:0;
  else if(k==='gpu'||k==='gpuTemp')level=s.gpuThrottled?3:s.gpuTemp>=84?2:0;
  else if(k==='drives')level=s.disk1Health>0||s.disk2Health>0?3:v>=65?2:0;
  else if(['memory','commit'].includes(k)&&v>=90||
          k==='battery'&&finite(v)&&v<=15||['vram','vramTemp'].includes(k)&&s.vramTemp>=96)level=2;
  const count=Math.max(1,Math.ceil(slot.seconds/(range==='slow'?5:1)));
  const noCapacity=k==='vram'&&!(s.vramTotal>0);
  if(noCapacity)sub='';
  const values=frameMissing||mediaMissing||noCapacity?[]:(model.series[k]||[]).slice(-count);
  const max=k==='vram'&&s.vramTotal>0?s.vramTotal:
    k==='cpuPower'?Math.max(253,finite(v)?v:0,...values.filter(finite)):model.maximum[k]||Math.max(1,...values.filter(finite));
  const pct=finite(v)&&!noCapacity?100*v/max:null;
  return {name,compact,value:value||'—',unit:value&&value!=='—'?u:'',sub,level,values,max,pct};
}
function sparkline(c,d,x,y,w,h,tone){
  if(d.values.length<2||w<=0)return;
  c.save();c.lineWidth=1.35*.86;c.strokeStyle=tone;c.globalAlpha=.95;
  let prev=null;
  d.values.forEach((v,i)=>{
    if(!finite(v)){prev=null;return}
    const a=x+i*w/(d.values.length-1),b=y+h*(1-Math.min(1,Math.max(v/d.max,0)));
    if(prev){c.beginPath();c.moveTo(prev[0],prev[1]);c.lineTo(a,b);c.stroke()}
    else if(!finite(d.values[i+1]))hudDot(c,a,b,1.25,tone);
    prev=[a,b];
  });
  if(prev)hudDot(c,prev[0],prev[1],1.35,tone);
  c.restore();
}
function paintCell(c,t,slot,d,i,n,x,w,k,chosen,severity){
  if(w<10)return;
  const style=d.showBalance?'badge':slot.style,badge=style==='badge'||slot.id==='guard'&&style==='label';
  const spark=style==='spark'&&d.values.length>=2;
  const level=slot.id==='guard'?Math.max(severity,d.level):d.level;
  const tone=alertTone(t,level,hudSecondary.has(slot.id)?t.rail:t.accent);
  const pad=w>=94?10:w>=75?7:w>=56?5:3;
  const left=x+(i?pad:Math.min(w*.13,12)),right=x+w-(i===n-1?Math.min(w*.12,12):pad);
  const room=Math.max(1,right-left);
  if(i)hudBox(c,x,7,1/k,34,t.secondary,.25);
  if(chosen||level){
    c.save();c.fillStyle=tone;c.globalAlpha=chosen ? .14 : .095;
    c.beginPath();c.roundRect(x+2,2,w-4,44,5);c.fill();c.restore();
    if(chosen)hudBox(c,x+w*.3,45.5,w*.4,1.5,tone);
  }
  if(level&&!badge)hudDot(c,x+w-5,5,1.8,tone);
  const value=d.value,word=/[\u2e80-\u9fff]/.test(value);
  const color=value==='—'?t.secondary:level||badge?tone:t.primary;
  let u=hudMeasure(c,'unit',d.unit),gap=u?['%','°C'].includes(d.unit)?2:3.5:0;
  if(style==='number'){
    for(const face of [word?'title':'big','compact']){
      const size=hudMeasure(c,face,value);
      if(size+u+gap>room)continue;
      const origin=left+(room-size-gap-u)*.5;
      put(c,face,value,origin,24,size,color);
      if(u)put(c,'unit',d.unit,origin+size+gap,25.5,u,t.secondary);
      return;
    }
  }
  const name=d.compact&&room<81?d.compact:d.name;
  let titleLeft=left;
  if(badge&&room>=43){
    const title=hudMeasure(c,'heading',name);
    if(title+22<=room){registerMark(c,left-1,13.2,.5,tone);titleLeft+=21}
    else if(title+10<=room){hudDot(c,left+2.5,13.2,2.4,tone);titleLeft+=10}
  }
  const headRoom=Math.max(0,right-titleLeft);
  const heading=headRoom>=54||hudMeasure(c,'heading',name)<=headRoom?'heading':'narrow';
  const used=hudMeasure(c,heading,name),free=headRoom-used;
  const above=spark&&free>=36;
  put(c,heading,name,titleLeft,13.2,headRoom,level?tone:t.secondary);
  if(style==='stack'&&free>=24&&d.sub&&d.sub!==d.unit&&hudMeasure(c,'detail',d.sub)<=free-5)
    put(c,'detail',d.sub,titleLeft+used+5,13.2,free-5,t.secondary,true);
  if(above){
    const sw=Math.min(68,free-7);
    sparkline(c,d,right-sw,7,sw-1,13,tone);
  }
  let face,size;
  const lastFace=word?(room>=54||hudMeasure(c,'heading',value)<=room?'heading':'narrow'):'caption';
  for(face of (word?['title','body',lastFace]:['value','compact',lastFace])){
    size=hudMeasure(c,face,value);
    if(size+u+gap<=room)break;
  }
  if(size+u+gap>room){
    if(!word&&!value.includes(':')&&u){
      face=hudMeasure(c,'compact',value)<=room?'compact':'narrow';
      if(hudMeasure(c,face,value)<=room&&u<=room){
        put(c,face,value,left,26.5,room,level?tone:t.primary);
        put(c,'unit',d.unit,left,39.5,room,t.secondary);
      }else put(c,'body','…',left,31,room,t.secondary);
      return;
    }
    u=gap=0;
  }
  if(style==='gauge')dial(c,left,43,room-1,d.pct,tone,t,k);
  const drawn=put(c,face,value,left,31.25,Math.max(0,room-gap-u),color);
  if(u)put(c,'unit',d.unit,left+drawn+gap,32.75,u+.2,t.secondary);
  const bottom=Math.min(62,room-drawn-gap-u-5);
  if(spark&&!above&&bottom>=16)sparkline(c,d,right-bottom,24,bottom-1,15,tone);
}
function paintBar(c,p,g,t,selection=-1,state=hudState()){
  const k=c.getTransform().a,pixelWidth=roundEven(g.width*k);
  const severity=state?2:Math.max(model.sample.severity||0,model.sample.brainAlert||0);
  surface(c,pixelWidth/k,roundEven(48*k)/k,t,k);
  const descriptions=[];
  p.slots.forEach((slot,i)=>{
    const r=g.slots[i],x=Math.floor(r.x*pixelWidth/g.width)/k;
    const end=Math.floor((r.x+r.width)*pixelWidth/g.width)/k;
    const d=state?{name:i?labels[slot.id]?.split('|')[0]||slot.id:'Pulse',value:i?'—':state,
      unit:'',level:i?0:2,values:[]}:slotData(slot,r.width);
    descriptions.push(d.name+'，'+d.value+(d.unit?' '+d.unit:''));
    c.save();c.beginPath();c.rect(x,0,end-x,48);c.clip();
    paintCell(c,t,state?{style:'label'}:slot,d,i,p.slots.length,x,end-x,k,i===selection,severity);
    c.restore();
  });
  return descriptions;
}
// The canvas keeps its native proportions. Hint at content beyond either
// edge without intercepting drag, touch, keyboard focus or the scrollbar.
function previewEdges(box){
  const left=box.scrollLeft>1,right=box.scrollWidth-box.clientWidth-box.scrollLeft>1;
  box.toggleAttribute('data-left',left);
  box.toggleAttribute('data-right',right);
}
// Compare the active draft to the same saved profile using one live sample.
function previewTools(){
  const hint=$('#hint');
  if($('#slotAt'))return;
  hint.innerHTML='<div class="slot-nav">'+
    '<button type="button" data-step-slot="-1" aria-label="选中前一项">'+icon('left')+'</button>'+
    '<span id="slotAt" role="status"></span>'+
    '<button type="button" data-step-slot="1" aria-label="选中后一项">'+icon('right')+'</button></div>'+
    '<span class="preview-guide">拖动排序 · 单击编辑</span><span class="pan-guide">横向滑动查看更多</span>'+
    '<button type="button" id="compareLayout" aria-expanded="false" aria-controls="savedPreview" disabled>'+
    icon('eye')+'对照已应用</button>';
  hint.insertAdjacentHTML('afterend','<div id="savedPreview" hidden><span></span><canvas id="savedPill" role="img"></canvas>'+
    '<div class="preview-scroll" tabindex="0" role="group" aria-label="已应用的展开预览，可横向滚动">'+
    '<canvas id="savedBar" role="img"></canvas></div><span class="pan-guide">横向滑动查看更多</span></div>');
  const draft=$('#preview'),original=$('#savedPreview .preview-scroll');
  for(const box of [draft,original])box.addEventListener('scroll',()=>previewEdges(box),{passive:true});
  const size=new ResizeObserver(entries=>{
    if(entries.some(e=>e.target===draft)){previewEdges(draft);preview()}
    if(entries.some(e=>e.target!==draft)){
      previewEdges(original);
      original.tabIndex=original.scrollWidth>original.clientWidth?0:-1;
    }
  });
  size.observe(draft);
  size.observe(original);
  size.observe($('#savedBar'));
}
function syncPillControls(){
  const p=config.profiles[page],before=saved.profiles[page];
  for(const field of ['pillLeft','pillRight']){
    const el=$('#'+field);
    if(!el.options.length)el.innerHTML=pillGroups.map(([group,rows])=>
      '<optgroup label="'+group+'">'+rows.map(([id,name])=>'<option value="'+id+'">'+name+'</option>').join('')+'</optgroup>').join('');
    if(el.value!==p[field])el.value=p[field];
    el.title=pillName(p[field])+' · 选择另一栏的读数将自动交换';
  }
  $('#pillReset').disabled=p.pillLeft==='cpu'&&p.pillRight==='gpu';
  const restore=$('#pillRestore');
  restore.hidden=before.pillLeft==='cpu'&&before.pillRight==='gpu';
  restore.disabled=p.pillLeft===before.pillLeft&&p.pillRight===before.pillRight;
  const action=settingsStale()?'还原本窗口原双栏':'还原本布局已应用的双栏';
  restore.title=action+' · '+pillName(before.pillLeft)+' / '+pillName(before.pillRight);
  restore.setAttribute('aria-label',action);
}
// Update both sides in one draft edit. Expanded slot history stays independent.
function setPillPair(left,right,action){
  const p=config.profiles[page];
  if(p.pillLeft===left&&p.pillRight===right)return;
  p.pillLeft=left;p.pillRight=right;
  syncPillControls();syncSlotTools();mark();preview();
  $('#pillNotice').textContent=(action?action+'，':'')+'左栏 '+pillName(left)+'，右栏 '+pillName(right);
}
$('#pillEditor').addEventListener('input',e=>{
  if(!config||saving||tab!==1||!e.target.matches('select'))return;
  const {pillLeft:left,pillRight:right}=config.profiles[page];
  const first=e.target.id==='pillLeft',id=e.target.value;
  if(id===(first?right:left)){
    setPillPair(right,left,'已自动交换');
    toast('两栏不能重复，已自动交换');
  }else setPillPair(first?id:left,first?right:id);
});
function syncPillPin(){
  const pinned=config.horizon.pinned,wasPinned=saved.horizon.pinned;
  const notice=$('#pillPinned');
  notice.hidden=!pinned&&!wasPinned;
  if(notice.hidden)return;
  const detail=model.demo?'模拟体验只在此处预览。':'要临时查看双栏，在托盘菜单中选「收起悬浮条」。';
  $('#pillPinGuide').textContent=pinned?
    (settingsStale()?'草稿中所有布局固定展开。':wasPinned?'所有布局已固定展开。':'应用后所有布局都会固定展开。')+detail:
    '草稿已取消所有布局的固定展开。'+(config.dodge?'应用后，移开鼠标会自动收起。':'应用后仍可手动收起。');
  $('#pillTogglePin').textContent=pinned?'取消固定展开':'恢复固定展开';
  $('#pillTogglePin').title='只更改草稿，应用后对所有布局生效';
}
function pillHint(p,state){
  if(state)return '采样状态优先显示';
  if(hudMemoryNotice(model.sample,state))return '内存告急 · 双栏暂隐';
  const pair=[p.pillLeft,p.pillRight];
  const empty=pair.filter(id=>id==='ping'&&!config.direct||id==='proxyPing'&&!config.proxy);
  if(empty.length){
    if(empty.some(id=>finite(model.sample[id])))return model.testing?'线路留空 · 延迟仅示例':'应用后不再探测此线路';
    return '线路留空 · 见网络探测';
  }
  if(pair.some(id=>model.frameFields.includes(id))&&!hasHudFrames(model.sample))return '— 等待前台帧采样';
  if(pair.some(id=>pillReading(id).value==='—'))return '— 表示暂时没有读数';
  return '按布局保存 · 预警优先';
}
function syncBackdrop(){
  const stage=$('.preview-stage');
  if(!stage?.querySelector('.backdrop-toggle'))return;
  const mode=StudioView.backdrop();
  stage.dataset.backdrop=mode==='system'?(document.documentElement.dataset.night==='true'?'dark':'light'):mode;
  for(const button of stage.querySelectorAll('[data-backdrop-mode]'))
    button.setAttribute('aria-pressed',String(button.dataset.backdropMode===mode));
}
new MutationObserver(syncBackdrop).observe(document.documentElement,{attributeFilter:['data-night']});
function updateLayoutCompare(){
  const p=config.profiles[page],before=saved.profiles[page];
  const button=$('#compareLayout');
  button.disabled=config.monitor===saved.monitor&&config.dock===saved.dock&&
    !['slots','theme','opacity','cut','refraction','pillLeft','pillRight'].some(k=>JSON.stringify(p[k])!==JSON.stringify(before[k]));
  button.title=button.disabled?'修改读数、配色或材质后可对照':'用同一时刻的读数查看原布局';
  if(button.disabled){
    button.setAttribute('aria-expanded','false');
    $('#savedPreview').hidden=true;
  }
  layoutStatus();
}
function preview(){
  if(!previewFrame&&tab===1)previewFrame=requestAnimationFrame(()=>{
    previewFrame=0;
    if(tab!==1||dragging>=0||!model)return;
    const p=config.profiles[page],id=themeId(p.theme),t=hudColors(p),g=geometryFor(p);
    const stage=$('#preview');
    const sig=JSON.stringify([id,p.slots.map(s=>s.id),g.width,g.slots]);
    if(stage.dataset.sig!==sig){
      stage.dataset.sig=sig;
      stage.innerHTML='<div class="rendered '+id+'" style="width:'+g.width+'px"><canvas aria-hidden="true"></canvas>'+
        g.slots.map((r,i)=>'<button draggable="true" data-slot="'+i+'" style="left:'+r.x+'px;width:'+r.width+'px;--tone:'+t.accent+'"></button>').join('')+'</div>';
      $('#width').textContent='收起 196 × 26 · 展开 '+g.width+' × 48 DIP';
    }
    const activeSlot=p.slots[selected],r=g.slots[selected];
    const key=JSON.stringify([page,selected,r,g.width,stage.clientWidth]);
    if(stage.dataset.view!==key){
      stage.dataset.view=key;
      if(r.x<stage.scrollLeft||r.width>stage.clientWidth)stage.scrollLeft=r.x;
      else if(r.x+r.width>stage.scrollLeft+stage.clientWidth)stage.scrollLeft=r.x+r.width-stage.clientWidth;
      previewEdges(stage);
    }
    const note=(selected+1)+' / '+p.slots.length+'　'+label(activeSlot.id)+' · '+r.width+' DIP';
    const hint=$('#slotAt');
    if(hint.textContent!==note)hint.textContent=note;
    const width=$('#slotWidth'),actual=activeSlot.width<80||activeSlot.width>320||!Number.isInteger(activeSlot.width)?
      '请填 80–320 的整数':(activeSlot.width===r.width?'实际 ':'按比例缩至 ')+r.width+' DIP';
    if(width&&width.textContent!==actual){
      width.textContent=actual;
      width.title='展开总宽有上限。超出时，按各项期望宽度分配剩余空间。';
    }
    $('[data-step-slot="-1"]').disabled=selected===0;
    $('[data-step-slot="1"]').disabled=selected===p.slots.length-1;
    const k=Math.min(3,Math.max(1,devicePixelRatio)),state=hudState();
    const pill=$('#capsule canvas'),notePill=pillHint(p,state);
    if($('#pillHint').textContent!==notePill)$('#pillHint').textContent=notePill;
    pill.setAttribute('aria-label',paintPill(hudCanvas(pill,196,26,k),t,state,p));
    const captions=paintBar(hudCanvas($('#preview canvas'),g.width,48,k),p,g,t,selected,state);
    const prior=$('#savedPreview');
    if(!prior.hidden){
      const original=saved.profiles[page],geo=geometryFor(original,saved.monitor),bar=$('#savedBar');
      const savedPill=$('#savedPill'),originalTheme=hudColors(original);
      const version=settingsStale()?'原设置':'已应用';
      savedPill.setAttribute('aria-label',version+'。'+paintPill(hudCanvas(savedPill,196,26,k),originalTheme,state,original,saved.dock));
      const caption=version+' · '+original.name+' · 收起 '+pillName(original.pillLeft)+' / '+pillName(original.pillRight)+
        ' · 展开 '+original.slots.length+' 项 · '+geo.width+' DIP';
      const heading=prior.querySelector('span');
      if(heading.textContent!==caption)heading.textContent=caption;
      const values=paintBar(hudCanvas(bar,geo.width,48,k),original,geo,originalTheme,-1,state);
      bar.setAttribute('aria-label',caption+'。'+values.join('；'));
    }
    for(const button of stage.querySelectorAll('[data-slot]')){
      const i=Number(button.dataset.slot),active=i===selected;
      button.classList.toggle('chosen',active);
      button.setAttribute('aria-pressed',String(active));
      button.setAttribute('aria-label','编辑第 '+(i+1)+' 项，'+label(p.slots[i].id));
      button.setAttribute('aria-keyshortcuts','ArrowLeft ArrowRight Home End Alt+ArrowLeft Alt+ArrowRight');
      button.title=captions[i]+' · ← → 选择，Alt + ← / → 排序';
    }
  });
}
// The stream reports connection loss without delivering another sample.
new MutationObserver(preview).observe($('.status'),{attributeFilter:['class']});
// Tabbing previews a possible target without selecting or reordering it.
// Chromium can leave just a sliver of the focused button inside this scroller.
$('#preview').addEventListener('focusin',e=>{
  const stage=e.currentTarget,button=e.target.closest('[data-slot]:focus-visible');
  if(!button)return;
  const viewport=stage.getBoundingClientRect(),target=button.getBoundingClientRect();
  const start=target.left-viewport.left-stage.clientLeft;
  if(target.width>=stage.clientWidth)stage.scrollLeft+=start+(target.width-stage.clientWidth)/2;
  else if(start<0)stage.scrollLeft+=start;
  else if(start+target.width>stage.clientWidth)stage.scrollLeft+=start+target.width-stage.clientWidth;
});
function exportPreview(){
  const p=config.profiles[page],g=geometryFor(p),w=Math.max(632,g.width+72),h=506;
  const canvas=document.createElement('canvas'),c=hudCanvas(canvas,w,h,2);
  const paper=model.themes['porcelain-light'],state=hudState();
  const stamp=state||((model.testing?'模拟读数　':'')+clock(model.sample.time,true));
  hudBox(c,0,0,w,h,paper.base);
  registerMark(c,36,38,.93,paper.accent);
  put(c,'header','Pulse　'+p.name,76,38,w-300,paper.primary);
  put(c,'body',stamp,w-247,38,211,paper.secondary,true);
  Object.entries(themes).forEach(([id,title],i)=>{
    const t=hudColors(p,id),y=87+i*145;
    hudBox(c,36,y-16,w-72,.75,paper.secondary,.32);
    put(c,'title',title,36,y+13,50,paper.primary);
    put(c,'body',themeDetails[id],86,y+13,w-339,paper.secondary);
    c.save();c.translate(w-232,y);paintPill(c,t,state,p);c.restore();
    c.save();c.translate(36,y+45);paintBar(c,p,g,t,-1,state);c.restore();
  });
  downloadCanvas(canvas,'Pulse-HUD-'+Date.now()+'.png');
}

const starterLayouts=[
  ['minimal','极简 4 项',[['guard','badge',146],['cpu','spark',132],['gpu','spark',132],['memory','gauge',128]]],
  ['daily','日常均衡',[['guard','badge',152],['fps','stack',134],['cpu','spark',134],['gpu','spark',134],
    ['vram','gauge',122],['memory','gauge',122],['down','stack',142],['clock','stack',118]]],
  ['gaming','竞技帧率',[['guard','label',148],['fps','label',132],['low','label',132],['p99','spark',132],
    ['cpu','label',140],['gpu','label',140],['vram','label',128],['memory','gauge',128]]],
  ['network','网络诊断',[['guard','badge',156],['down','spark',176],['up','spark',176],['ping','stack',154],
    ['proxyPing','stack',154],['tun','stack',150],['clock','stack',124]]]
].map(([id,name,rows])=>({id,name,slots:rows.map(([id,style,width])=>({id,style,width,seconds:60}))}));
// Keep small, profile-local histories for the readout list. A new config from
// apply/discard/merge has new profile objects and cannot inherit stale edits.
const slotHistories=new WeakMap();
const profileMaterials=new WeakMap();
function slotHistory(){
  const p=config.profiles[page];
  if(!slotHistories.has(p))slotHistories.set(p,{back:[],forward:[],editing:null,selection:0});
  return slotHistories.get(p);
}
function slotSnapshot(reason){
  return {reason,selected,items:structuredClone(config.profiles[page].slots)};
}
function rememberSlots(reason,editing=null){
  const h=slotHistory();
  if(editing&&editing===h.editing)return;
  const before=slotSnapshot(reason);
  if(editing)before.redo=h.forward.slice();
  h.back.push(before);
  if(h.back.length>30)h.back.shift();
  h.forward.length=0;
  h.editing=editing;
}
function restoreSlots(redo){
  const h=slotHistory(),from=redo?h.forward:h.back,to=redo?h.back:h.forward;
  if(!from.length)return;
  const prior=from.pop();
  to.push(slotSnapshot(prior.reason));
  h.editing=null;
  config.profiles[page].slots=prior.items;
  selected=prior.selected;
  slots();mark();
  toast((redo?'已重做':'已撤回')+prior.reason+'，只更改本布局的展开读数');
}
function sameSlots(a,b){
  return a.length===b.length&&a.every((s,i)=>['id','style','width','seconds'].every(k=>s[k]===b[i][k]));
}
function slotTools(){
  if($('#starterRow'))return;
  const add=$('#add');
  const tools=document.createElement('div');
  tools.className='slot-tools';
  tools.innerHTML='<button type="button" id="slotUndo" aria-label="撤回读数编辑" aria-keyshortcuts="Control+z">'+icon('undo')+'</button>'+
    '<button type="button" id="slotRedo" aria-label="重做读数编辑" aria-keyshortcuts="Control+y Control+Shift+z">'+icon('undo')+'</button>';
  add.before(tools);tools.append(add);
  $('.slot-head').insertAdjacentHTML('beforebegin',
    '<div id="starterRow" class="starter-bar" role="group" aria-label="一键组合，替换本布局的展开读数">'+
    '<span>一键组合</span>'+starterLayouts.map(p=>'<button type="button" data-starter="'+p.id+'">'+p.name+'</button>').join('')+
    '</div><p id="slotGuide" class="small">组合只替换展开读数，可撤回。收起双栏保持不变。</p>'+
    '<button id="fixSlot" type="button" class="plain" hidden></button>'+
    '<p id="probeTip" class="small" hidden><span></span><button class="plain" id="showProbes">查看线路'+icon('arrow',14)+'</button></p>');
}
function invalidSlot(){
  for(const [profile,p] of config.profiles.entries())for(const [index,s] of p.slots.entries()){
    if(!Number.isInteger(s.width)||s.width<80||s.width>320)return {profile,index,field:'width'};
    if(!Number.isInteger(s.seconds)||s.seconds<5||s.seconds>300)return {profile,index,field:'seconds'};
  }
  return null;
}
function syncSlotTools(){
  const list=config.profiles[page].slots,h=slotHistory();
  // Typing back the original number in one edit must not consume an undo
  // step or invalidate a redo that the user has not replaced.
  if(h.editing&&h.back.length&&sameSlots(h.back.at(-1).items,list)){
    h.forward=h.back.pop().redo||[];
    h.editing=null;
  }
  for(const [selector,stack,action] of [['#slotUndo',h.back,'撤回'],['#slotRedo',h.forward,'重做']]){
    const button=$(selector);
    button.disabled=!stack.length;
    button.title=action+(stack.at(-1)?.reason||'读数编辑')+(selector==='#slotUndo'?' · Ctrl+Z':' · Ctrl+Y');
  }
  const issue=invalidSlot(),fix=$('#fixSlot');
  fix.hidden=!issue;
  $('#slotGuide').hidden=!!issue;
  if(issue)fix.textContent='定位第 '+(issue.profile+1)+' 套布局第 '+(issue.index+1)+' 项 · '+
    (issue.field==='width'?'宽度应为 80–320 DIP':'时长应为 5–300 秒');
  for(const p of starterLayouts){
    const button=$('[data-starter="'+p.id+'"]');
    button.setAttribute('aria-pressed',String(sameSlots(list,p.slots)));
    button.title='替换为 '+p.slots.length+' 项 · '+p.slots.map(s=>label(s.id)).join('、');
  }
  const p=config.profiles[page],missing=[],pair=[p.pillLeft,p.pillRight];
  if(!config.direct&&(pair.includes('ping')||list.some(s=>['ping','jitter','loss'].includes(s.id))))missing.push('A');
  if(!config.proxy&&(pair.includes('proxyPing')||list.some(s=>['proxyPing','proxyJitter','proxyLoss'].includes(s.id))))missing.push('B');
  $('#probeTip').hidden=!missing.length;
  if(missing.length){
    const demo=model.testing&&missing.some(k=>finite(model.sample[k==='A'?'ping':'proxyPing']));
    $('#probeTip span').textContent='线路 '+missing.join('、')+' 留空，应用后不探测。'+(demo?'当前延迟为示例。':'');
    $('#showProbes').dataset.probe=missing[0]==='A'?'direct':'proxy';
  }
  updateLayoutCompare();
}
// Pick an unused, currently available reading where possible. A probe
// is never enabled and adding a slot never writes a sample to the config.
function nextSlotId(p){
  const used=new Set(p.slots.map(s=>s.id));
  const network=used.has('ping')||used.has('proxyPing')||used.has('up')&&used.has('down');
  const gaming=p.scenes.some(id=>id==='Competitive'||id==='HeavyGame')||used.has('low');
  const order=[
    ...(network?['down','up',...(config.direct?['ping','jitter','loss']:[]),...(config.proxy?['proxyPing','proxyJitter','proxyLoss']:[]),'tun','tunUp']:[]),
    ...(gaming?['fps','low','p99','spikes','gpu','vram','cpu']:[]),
    'cpuTemp','gpuPower','available','commit','cpu','gpu','memory','p99','down','up','dpc','pCore',
    'eCore','cpuPower','gpuTemp','vram','fan','fps'
  ].filter(id=>hasOwn(labels,id)&&!used.has(id));
  return order.find(id=>finite(model.sample[hudAlias[id]||id])&&
    (!model.frameFields.includes(id)||hasHudFrames(model.sample)))||order[0]||'cpu';
}
// The native list also offers HUD-only fields, such as time and foreground
// status, which are deliberately excluded from the numeric scope selectors.
function slotOptions(p){
  const all=new Set(Object.keys(labels).filter(id=>includeMetric(id)||p.slots.some(s=>s.id===id)));
  const extras=[[],['limitMask'],[],['phiStutter'],['drives','disk1Probe2','disk1Probe3','disk2Probe2','disk2Probe3'],['netTop'],[]];
  const sections=[['状态与时间',['guard','clock']],...domains.map((title,i)=>[title,[...metricIds[i],...(extras[i]||[])]])];
  sections.push(['其他',[...all]]);
  return sections.map(([title,ids])=>[title,ids.filter(id=>all.delete(id))]).filter(([,ids])=>ids.length);
}
function slotSelector(path,sections,w,i){
  return '<select aria-label="第 '+(i+1)+' 项指标" title="'+esc(label(w.id))+'" data-path="'+path+'id">'+sections.map(([title,ids])=>
    '<optgroup label="'+esc(title)+'">'+ids.map(id=>'<option value="'+esc(id)+'" '+(id===w.id?'selected':'')+'>'+
      esc(label(id))+'</option>').join('')+'</optgroup>').join('')+'</select>';
}
function slotFields(w,path){
  const width=field('期望宽度 · DIP',input(path+'width',w.width,'number','min="80" max="320" required'));
  const bad=!Number.isInteger(w.seconds)||w.seconds<5||w.seconds>300;
  const history=w.style==='gauge'&&(model.maximum[w.id]===0||w.id==='cpuPower')?'量程参考 · 秒':
    w.style==='spark'||bad?'历史窗口 · 秒':'';
  // Retain the stored window when it has no effect on this presentation.
  // Keep an invalid edit reachable until the user can correct it.
  return width+(history?field(history,input(path+'seconds',w.seconds,'number','min="5" max="300" required')):'')+
    '<span id="slotWidth" class="small"></span>';
}
// Selecting a different cell must not rebuild 18 native metric menus or
// discard the focused option. Replace just the small set of extra fields.
function selectSlot(index,refresh=false){
  const p=config.profiles[page];
  if(index<0||index>=p.slots.length||index===selected&&!refresh)return;
  const row=$('#slots .slot[data-slot="'+index+'"]');
  if(!row)return;
  const old=$('#slots .slot.active');
  old?.classList.remove('active');
  old?.querySelector('.slot-edit')?.remove();
  selected=index;
  row.classList.add('active');
  const base='profiles.'+page+'.slots.'+index+'.';
  row.insertAdjacentHTML('beforeend','<div class="slot-edit">'+slotFields(p.slots[index],base)+'</div>');
  preview();
}
$('#slots').addEventListener('input',e=>{
  const input=e.target;
  if(!config||saving||tab!==1||!input.dataset.path)return;
  const k=input.dataset.path.split('.').at(-1);
  rememberSlots(({width:'调整宽度',seconds:'调整时长',style:'更换样式',id:'更换读数'})[k],input.type==='number'?input:null);
});
$('#slots').addEventListener('focusout',e=>{
  if(config&&tab===1&&slotHistory().editing===e.target){
    const h=slotHistory();
    h.editing=null;
    if(h.back.length)delete h.back.at(-1).redo;
  }
});
document.addEventListener('change',e=>{
  const row=e.target.closest('#slots .slot');
  if(!config||saving||tab!==1||!row)return;
  if(e.target.matches('select')){
    e.target.title=e.target.selectedOptions[0]?.text||'';
    selectSlot(+row.dataset.slot,true);
  }
});
function slots(){
  const p=config.profiles[page],base='profiles.'+page+'.slots.';
  selected=Math.min(selected,p.slots.length-1);
  const choices=slotOptions(p);
  slotTools();
  $('#slots').innerHTML=p.slots.map((w,i)=>{
    const path=base+i+'.',pos='第 '+(i+1)+' 项';
    return '<div class="slot '+(selected===i?'active':'')+'" data-slot="'+i+'" draggable="true">'+
      '<button aria-label="编辑第 '+String(i+1).padStart(2,'0')+' 项" data-edit="'+i+'" class="grip" aria-keyshortcuts="Alt+ArrowUp Alt+ArrowDown" title="拖动排序，或按 Alt + ↑ / ↓ 移动">'+icon('handle',18)+String(i+1).padStart(2,'0')+'</button>'+
      slotSelector(path,choices,w,i)+select(path+'style',styles,w.style,'第 '+(i+1)+' 项样式')+
      '<button data-move="-1" aria-label="上移" title="上移'+pos+'" '+(i?'':'disabled')+'>'+icon('up')+'</button>'+
      '<button data-move="1" aria-label="下移" title="下移'+pos+'" '+(i===p.slots.length-1?'disabled':'')+'>'+icon('down')+'</button>'+
      '<button data-remove="'+i+'" aria-label="移除组件" title="移除'+pos+'" '+(p.slots.length===1?'disabled':'')+'>'+icon('cross')+'</button>'+
      (selected===i?'<div class="slot-edit">'+slotFields(w,path)+'</div>':'')+'</div>';
  }).join('');
  $('#slotCount').textContent=p.slots.length+' / 18';
  $('#add').disabled=p.slots.length>=18;
  syncSlotTools();
  preview();
}
function layoutStatus(){
  const stale=settingsStale(),version=stale?'原设置':'已应用';
  const label=stale?'布局待同步，预览保留本窗口的修改':
    '正在使用「'+saved.profiles[model.page].name+'」'+(saved.auto?'　随场景切换':'　固定布局');
  if($('#layoutStatus').textContent!==label)$('#layoutStatus').textContent=label;
  setText($('#compareLayout').lastChild,'对照'+version);
  setAttr($('#savedPreview .preview-scroll'),'aria-label',version+'的展开预览，可横向滚动');
  const button=$('#useProfile'),chosen=!config.auto&&config.page===page;
  const pending=chosen&&(saved.auto||saved.page!==page);
  // A selected profile can still have unapplied edits. Scope this cue to
  // the displayed layout and shared placement, never another page's draft.
  const p=config.profiles[page],original=saved.profiles[page];
  const edited=pending||!$('#compareLayout').disabled||config.horizon.pinned!==saved.horizon.pinned||
    config.dockOffset!==saved.dockOffset||p.name!==original.name||JSON.stringify(p.scenes)!==JSON.stringify(original.scenes);
  const state=$('#previewState'),caption=edited?'草稿预览 · 未应用':'悬浮条预览';
  if(state.textContent!==caption)state.textContent=caption;
  state.toggleAttribute('data-draft',edited);
  button.disabled=chosen;
  const action=!chosen?'始终用这套布局':stale?'草稿已选此布局':pending?'待应用此布局':model.page!==page?'已选此布局':
    edited?'当前布局 · 待应用':'正在使用';
  if(button.textContent!==action)button.innerHTML=(!chosen?icon('pin'):edited?'':icon('check'))+action;
  button.title=chosen?'':'关闭按场景切换，始终使用这套布局';
}
function sceneSummary(){
  layoutStatus();
  for(const input of $$('#layout [data-scene]')){
    const index=config.profiles.findIndex(p=>p.scenes.includes(input.dataset.scene));
    const name=index<0?'常用布局':index===page?'本布局':config.profiles[index].name||'未命名';
    const owner=input.closest('label').querySelector('small');
    owner.textContent=name;
    owner.title=index<0?'未指定时使用常用布局':name;
  }
  const hint=$('#sceneSummary');
  if(!hint)return;
  const pinned=config.profiles[config.page].name||'未命名';
  hint.textContent=(config.auto?'未指定时使用「'+pinned+'」。':'已固定「'+pinned+'」，重新开启按场景切换后才使用下方分配。')+
    '勾选会将对应场景转到这套布局。';
}
function autoCollapseControl(){
  const pinned=config.horizon.pinned;
  return check('dodge','移开后自动收起',config.dodge,pinned?'未固定展开时生效':'',pinned);
}
$('#layout').addEventListener('change',e=>{
  if(!config||saving||tab!==1)return;
  // The input event has already updated the draft. Leave the focused
  // switch in the DOM and preserve the user's stored collapse preference.
  if(e.target.dataset.path==='horizon.pinned')
    $('#layout [data-path="dodge"]').closest('label').outerHTML=autoCollapseControl();
  if(['horizon.pinned','dodge'].includes(e.target.dataset.path))syncPillPin();
  if(e.target.dataset.path==='auto')sceneSummary();
  else if(['horizon.pinned','dockOffset'].includes(e.target.dataset.path))layoutStatus();
});
function workshop(){
  const c=config,p=c.profiles[page],h=c.horizon,base='profiles.'+page+'.';
  const active=themeId(p.theme),t=model.themes[active];
  segment($('#profiles'),c.profiles.map(x=>x.name),page,'data-profile');
  previewTools();
  syncPillControls();
  syncPillPin();
  const stage=$('.preview-stage');
  if(stage&&!stage.querySelector('.backdrop-toggle')){
    const head=stage.querySelector('.row');
    const wrap=document.createElement('div');
    wrap.className='backdrop-toggle';
    wrap.setAttribute('role','group');
    wrap.setAttribute('aria-label','模拟桌面背景');
    wrap.innerHTML='<button type="button" data-backdrop-mode="system" title="跟随控制台明暗">随界面</button>'+
      '<button type="button" data-backdrop-mode="light">浅色壁纸</button>'+
      '<button type="button" data-backdrop-mode="dark">深色壁纸</button>';
    head.append(wrap);
  }
  syncBackdrop();
  $('#themes').innerHTML=Object.entries(themes).map(([id,name])=>{
    const m=model.themes[id];
    return '<button data-theme="'+id+'" aria-pressed="'+(id===active)+'" class="theme '+(id===active?'sel':'')+
      '" title="'+themeDetails[id]+'">'+themeSample(m)+name+(id===active?icon('check',15):'')+'</button>';
  }).join('');
  $('#materials').innerHTML=[
    ['opacity','底色不透明度',.18,1,.01],['cut','展开圆角',0,24,1],['refraction','边线深浅',0,2,.05]
  ].map(([k,title,min,max,step])=>{
    const value=p[k]<0?t[k]:p[k];
    return field(title,input(base+k,value,'range','min="'+min+'" max="'+max+'" step="'+step+'"')+'<output>'+formatMaterial(k,value)+'</output>');
  }).join('')+'<button id="resetMat">恢复主题默认值</button>';
  const monitors=Object.fromEntries(Array.from({length:model.monitors},(_,i)=>[i,i?'副屏 '+i:'主屏']));
  if(!hasOwn(monitors,c.monitor))monitors[c.monitor]='原显示器 · 未连接';
  const anchors={'-1':'靠右留空',0:'靠左',5000:'居中',10000:'靠右'};
  if(!hasOwn(anchors,c.dockOffset))anchors[c.dockOffset]='自定义 · '+num(c.dockOffset/100,1)+'%';
  const docks={top:'贴顶',bottom:'贴底',float:'上次拖动位置'};
  if(c.dock==='taskbar')docks.taskbar='任务栏上方';
  $('#layout').innerHTML='<div class="controls">'+
    field('布局名称',input(base+'name',p.name,'text','maxlength="16" required'))+
    field('显示器',select('monitor',monitors,c.monitor))+
    field('停靠位置',select('dock',docks,c.dock))+
    (c.dock==='float'?'':field('水平位置',select('dockOffset',anchors,c.dockOffset)))+
    field('常用布局',select('page',Object.fromEntries(c.profiles.map((p,i)=>[i,p.name])),c.page))+
    field('按住速览',select('horizon.peekKey',{RAlt:'右 Alt',ScrollLock:'Scroll Lock',None:'关闭'},h.singleKeyPeek?h.peekKey:'None'))+'</div>'+
    '<div class="switches">'+check('auto','按场景切换',c.auto)+check('horizon.pinned','固定展开',h.pinned)+
    check('horizon.ceilingKiss','悬停 260 ms 展开',h.ceilingKiss)+autoCollapseControl()+
    check('horizon.topEdgeWheel','展开时滚轮切换布局',h.topEdgeWheel)+check('gamePassThrough','与游戏同屏时隐藏',c.gamePassThrough)+
    check('reduceMotion','减少动态效果',c.reduceMotion)+check('logging','本地记录',c.logging)+'</div>'+
    '<p class="text">单击小条展开。左键点读数看详情，中键点读数直接看该项走势。单击曲线定格，再点曲线或顶部「定格」回到实时。</p>'+
    '<h3>使用此布局的场景</h3><p class="text" id="sceneSummary"></p><div class="checks">'+Object.entries(scenes).map(([id,name])=>
      '<label><input type="checkbox" data-scene="'+id+'" '+(p.scenes.includes(id)?'checked':'')+'><span>'+name+'<small></small></span></label>').join('')+'</div>'+
    '<h3>资源使用</h3><div class="switches">'+check('lite','轻量绘制',c.lite)+check('fullGpu','完整显卡诊断',c.fullGpu)+'</div>'+
    '<p class="text">轻量绘制适用于图形设备异常时。完整显卡诊断可能增加驱动查询和内存占用。</p>';
  $('#probes').innerHTML=field('线路 A · 系统路由',input('direct',c.direct,'text','placeholder="IPv4 或 IPv4:端口" maxlength="64"'))+
    field('线路 B · 对照或本机代理',input('proxy',c.proxy,'text','placeholder="http://127.0.0.1:7890/1.1.1.1:443" maxlength="100"'))+
    '<p class="text">留空关闭探测。IPv4 使用 ICMP，附加端口后使用 TCP。仅线路 B 的本机 HTTP 代理格式执行 CONNECT。丢失率表示探测失败比例。</p>';
  slots();sceneSummary();
}
function formatMaterial(k,value){
  return k==='opacity'?Math.round(value*100)+'%':k==='cut'?value+' DIP':Number(value).toFixed(2);
}
function moveSlot(from,to){
  const list=config.profiles[page].slots;
  if(from<0||to<0||from>=list.length||to>=list.length||from===to)return;
  rememberSlots('移动第 '+(from+1)+' 项');
  list.splice(to,0,list.splice(from,1)[0]);
  selected=to;slots();mark();
}
// Preview arrows select without jumping to the form. Alt + arrows also
// reorders the item. On a handle use up/down and leave native inputs alone.
$('#workshop').addEventListener('keydown',e=>{
  if(!config||saving||tab!==1||dragging>=0||e.isComposing)return;
  if(e.ctrlKey||e.metaKey){
    // Preserve the browser's own text undo and never roll back another form.
    if(e.altKey||e.target.closest('input,select')||!e.target.closest('#slots,#starterRow,.slot-tools,#preview'))return;
    const key=e.key.toLowerCase();
    if(key!=='z'&&key!=='y')return;
    const redo=key==='y'||e.shiftKey;
    const button=$(redo?'#slotRedo':'#slotUndo');
    e.preventDefault();
    if(!button.disabled){
      button.click();
      if(!button.disabled)button.focus({preventScroll:true});
    }
    return;
  }
  if(e.shiftKey)return;
  const previewButton=e.target.closest('#preview [data-slot]'),handle=e.target.closest('.grip');
  if(!previewButton&&!handle)return;
  const index=Number(previewButton?.dataset.slot??handle.dataset.edit);
  const limit=config.profiles[page].slots.length-1;
  const step=previewButton?({ArrowLeft:-1,ArrowRight:1})[e.key]:({ArrowUp:-1,ArrowDown:1})[e.key];
  if(!step&&(!previewButton||!['Home','End'].includes(e.key)))return;
  e.preventDefault();
  const next=Math.max(0,Math.min(limit,step?index+step:e.key==='Home'?0:limit));
  const reorder=e.altKey&&next!==index;
  if(reorder)moveSlot(index,next);
  else selectSlot(next);
  if(handle)$('.slot.active .grip').focus();
  else{
    // Only a reorder can replace the canvas overlay. Immediate navigation
    // must not steal focus back from a Tab press on the following frame.
    const focus=()=>$('#preview [data-slot="'+next+'"]')?.focus({preventScroll:true});
    if(!reorder)focus();
    else requestAnimationFrame(()=>{
      if(tab===1&&(document.activeElement===previewButton||
        !previewButton.isConnected&&document.activeElement===document.body))focus();
    });
  }
});
$('#workshop').addEventListener('dragstart',e=>{
  const b=e.target.closest('[data-slot]');
  if(!b||e.target.matches('input,select'))return;
  dragging=+b.dataset.slot;e.dataTransfer.effectAllowed='move';
  e.dataTransfer.setData('text/plain',String(dragging));
});
$('#workshop').addEventListener('dragover',e=>{
  const b=e.target.closest('[data-slot]');
  if(b&&dragging>=0){e.preventDefault();e.dataTransfer.dropEffect='move';b.classList.add('drag')}
});
$('#workshop').addEventListener('dragleave',e=>e.target.closest('[data-slot]')?.classList.remove('drag'));
$('#workshop').addEventListener('drop',e=>{
  const b=e.target.closest('[data-slot]');
  if(b&&dragging>=0){e.preventDefault();moveSlot(dragging,+b.dataset.slot)}
  dragging=-1;
  $$('#workshop .drag').forEach(el=>el.classList.remove('drag'));
});
document.addEventListener('dragend',()=>{dragging=-1;$$('.drag').forEach(el=>el.classList.remove('drag'));preview()});
$('#workshop').addEventListener('click',e=>{
  const el=e.target.closest('button');
  if(!model||saving||el?.disabled)return;
  const p=config.profiles[page],slot=e.target.closest('[data-slot]');
  if(!el){
    if(slot&&!e.target.closest('input,select,label'))selectSlot(+slot.dataset.slot);
    return;
  }
  const d=el.dataset;
  if(d.stepSlot){
    selectSlot(selected+Number(d.stepSlot));
    return;
  }
  if(d.backdropMode){
    if(d.backdropMode!==StudioView.backdrop())StudioView.setBackdrop(d.backdropMode);
    syncBackdrop();
    return;
  }
  if(d.starter){
    const preset=starterLayouts.find(x=>x.id===d.starter);
    if(!preset)return;
    if(sameSlots(p.slots,preset.slots))return toast('当前读数与这套组合一致');
    rememberSlots('套用「'+preset.name+'」');
    p.slots=structuredClone(preset.slots);
    selected=0;slots();mark();
    toast('已更新「'+preset.name+'」展开读数，收起双栏保持不变');
    return;
  }
  if(d.profile!=null){
    if(page===+d.profile)return;
    slotHistory().selection=selected;
    page=+d.profile;selected=slotHistory().selection;
    $('#savedPreview').hidden=true;
    $('#compareLayout').setAttribute('aria-expanded','false');
    workshop();$('#profiles [aria-pressed=true]').focus({preventScroll:true});return;
  }
  if(d.theme){
    if(d.theme===themeId(p.theme))return;
    // Switching away and back is a comparison, not a material reset.
    const cache=profileMaterials.get(p)||new Map();
    cache.set(themeId(p.theme),{theme:p.theme,opacity:p.opacity,cut:p.cut,refraction:p.refraction});
    profileMaterials.set(p,cache);
    Object.assign(p,cache.get(d.theme)||{theme:d.theme,opacity:-1,cut:-1,refraction:-1});
    workshop();mark();
    $('#themes [aria-pressed=true]').focus({preventScroll:true});return;
  }
  if(d.slot!=null||d.edit!=null){
    selectSlot(+(d.slot??d.edit));
    $('.slot.active').scrollIntoView({block:'nearest'});
    $(d.slot!=null?'.slot.active select':'.slot.active .grip').focus({preventScroll:true});return;
  }
  if(d.move!=null){
    moveSlot(+slot.dataset.slot,+slot.dataset.slot+Number(d.move));
    const btn=$('.slot.active [data-move="'+d.move+'"]');
    (btn.disabled?$('.slot.active .grip'):btn).focus();
    return;
  }
  if(d.remove!=null&&p.slots.length>1){
    rememberSlots('移除第 '+(+d.remove+1)+' 项');
    if(+d.remove<selected)selected--;
    p.slots.splice(+d.remove,1);slots();mark();$('.slot.active .grip').focus({preventScroll:true});return;
  }
  switch(el.id){
    case 'pillTogglePin':
      $('#layout [data-path="horizon.pinned"]').click();
      $('#pillNotice').textContent=config.horizon.pinned?'草稿已恢复固定展开':'草稿已取消固定展开';
      if($('#pillPinned').hidden)$('#pillLeft').focus({preventScroll:true});
      break;
    case 'pillSwap':setPillPair(p.pillRight,p.pillLeft,'已交换');break;
    case 'pillRestore':case 'pillReset':{
      const before=saved.profiles[page];
      if(el.id==='pillRestore')setPillPair(before.pillLeft,before.pillRight,settingsStale()?'已还原原双栏':'已还原已应用的双栏');
      else setPillPair('cpu','gpu','已恢复默认双栏');
      $('#pillLeft').focus({preventScroll:true});
      break;
    }
    case 'slotUndo':case 'slotRedo':{
      restoreSlots(el.id==='slotRedo');
      if(el.disabled)$(el.id==='slotUndo'?'#slotRedo':'#slotUndo').focus({preventScroll:true});
      break;
    }
    case 'fixSlot':{
      const issue=invalidSlot();
      if(!issue)break;
      if(issue.profile!==page)$('#profiles [data-profile="'+issue.profile+'"]').click();
      selectSlot(issue.index);
      const input=$('.slot.active [data-path$=".'+issue.field+'"]');
      input.scrollIntoView({block:'center'});input.focus({preventScroll:true});input.reportValidity();break;
    }
    case 'showProbes':{
      const target=$('#probes [data-path="'+d.probe+'"]');
      target.scrollIntoView({block:'center'});target.focus({preventScroll:true});break;
    }
    case 'compareLayout':{
      const prior=$('#savedPreview');
      prior.hidden=!prior.hidden;
      el.setAttribute('aria-expanded',String(!prior.hidden));
      preview();break;
    }
    case 'useProfile':
      config.page=page;config.auto=false;workshop();mark();
      toast(saved.auto?'应用后将关闭按场景切换':saved.page!==page?'应用后始终使用这套布局':'已恢复当前布局选择');break;
    case 'savePreview':exportPreview();break;
    case 'add':{
      if(p.slots.length>=18)return;
      rememberSlots('添加读数');
      const id=nextSlotId(p);
      p.slots.push({id,style:'spark',width:132,seconds:60});
      selected=p.slots.length-1;slots();mark();
      $('.slot.active').scrollIntoView({block:'nearest'});
      $('.slot.active select').focus({preventScroll:true});break;
    }
    case 'resetMat':p.cut=p.opacity=p.refraction=-1;workshop();mark();break;
  }
});
