"use strict";
// The browser paints the retained HUD geometry locally. Draggable buttons
// above the canvas share its DIP boundaries and survive live sample changes.
const styles={number:'突出数字',label:'标签与数值',spark:'微趋势线',stack:'双层摘要',gauge:'用量条',badge:'状态标记'};
let dragging=-1,previewFrame=0;
function geometryFor(p){
  const n=p.slots.length,weights=p.slots.map(w=>Math.max(80,Math.min(320,Math.floor(w.width)||80)));
  const total=weights.reduce((a,b)=>a+b,0);
  const maximum=model.desktopWidths[config.monitor]||model.desktopWidths[0]||1920;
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
  colors.oled=id==='tactical-oled';
  return colors;
}
function pillRect(c,x,y,w,h,r,color,alpha=1){
  if(w<=0||h<=0)return;
  c.save();c.globalAlpha=alpha;c.fillStyle=color;
  c.beginPath();c.roundRect(x,y,w,h,Math.min(w/2,h/2,r));c.fill();c.restore();
}
function surface(c,w,h,t){
  const r=Math.min(t.cut,h/2);
  pillRect(c,0,0,w,h,r,t.base,t.opacity);
  if(!t.oled){
    const sheen=c.createLinearGradient(0,0,w,h);
    sheen.addColorStop(0,t.accent+'0e');sheen.addColorStop(.5,t.rail+'04');sheen.addColorStop(1,t.rail+'0b');
    pillRect(c,0,0,w,h,r,sheen,t.opacity);
  }
  c.save();
  c.beginPath();c.roundRect(.5,.5,w-1,h-1,r);c.strokeStyle=t.rail;
  c.lineWidth=1;c.globalAlpha=Math.min(1,t.refraction*.2);c.stroke();c.restore();
}
function font(c,px,bold=false){
  c.font=(bold?'600 ':'400 ')+px+'px "Segoe UI","Microsoft YaHei UI",sans-serif';
}
function put(c,value,x,y,width,color){
  c.fillStyle=color;c.textBaseline='middle';
  const s=String(value);
  if(width<3)return 0;
  let v=s;
  if(c.measureText(v).width>width){
    const a=Array.from(s);
    while(a.length&&c.measureText(a.join('')+'…').width>width)a.pop();
    v=a.join('')+'…';
  }
  if(c.measureText(v).width>width)return 0;
  c.fillText(v,x,y);return c.measureText(v).width;
}
function paintPill(c,t){
  const s=model.sample;
  surface(c,196,26,{...t,cut:13});
  c.save();
  c.strokeStyle=s.severity||s.brainAlert?t.critical:t.accent;
  c.lineWidth=1.6;c.lineJoin='round';c.lineCap='round';
  c.stroke(new Path2D('M11 13h3l2.4-5.2 3.8 10.3 3-6.8 2.1 1.7h2.7'));
  font(c,11.5);put(c,'CPU',37,13,24,t.secondary);put(c,'GPU',106,13,25,t.secondary);
  font(c,13.5,true);
  put(c,finite(s.cpu)?num(s.cpu,0)+'%':'—',63,13,37,t.primary);
  put(c,finite(s.gpu)?num(s.gpu,0)+'%':'—',133,13,37,t.primary);
  c.strokeStyle=t.secondary;
  c.stroke(new Path2D(['bottom','taskbar'].includes(config.dock)?'M176 15l4-4 4 4':'M176 11l4 4 4-4'));
  c.restore();
}
function slotData(slot,w){
  const s=model.sample,k=slot.id;
  const alias={audio:'volume',mic:'micMuted',vram:'vramUsed',topCpu:'topCpuPct',tun:'tunDown',limitMask:'gpuLimitMask'};
  let v=s[alias[k]||k],name=label(k),u=unit(k),sub='',level=0;
  if(k==='drives')v=Math.max(...[1,2].filter(diskPresent).map(i=>s['disk'+i+'Temp']).filter(finite));
  if(model.frameFields.includes(k)&&(!s.foregroundFrames||k==='spikes'&&s.frameCount<10))v=null;
  let value=num(v,['GiB','ms','核','MiB/s'].includes(u)?1:0);
  const temp=(prefix,d)=>finite(d)?prefix+' '+num(d,0)+'°C':prefix;
  const speed=d=>!finite(d)?'—':d>=1024?num(d/1024,1)+' MiB/s':num(d,0)+' KiB/s';
  switch(k){
    case 'guard':
      name=s.sceneName||'状态';
      level=Math.max(s.severity,s.brainAlert);
      value=level?s.warning||s.brainStatus||'查看预警':s.paused?'已暂停':s.leases?'已让路':s.thermalGrade?'控温中':s.authority==='Active'?'正常':'观察中';
      break;
    case 'fps':name=s.foregroundFrames?s.frameSource||'帧率':'帧率';sub='1% '+num(s.low,0);break;
    case 'cpu':name=temp('CPU',s.cpuTemp);sub='P '+num(s.pCore,0)+'  E '+num(s.eCore,0);break;
    case 'gpu':name=temp('GPU',s.gpuTemp);sub=num(s.gpuPower,0)+' W';break;
    case 'vram':name=temp('显存',s.vramTemp);sub='/ '+num(s.vramTotal,1)+' GiB';break;
    case 'memory':sub='提交 '+num(s.commit,0)+'%';break;
    case 'drives':{
      const drives=[1,2].filter(diskPresent);
      name=drives.length===1&&s['disk'+drives[0]+'Label']?diskName(drives[0])+' 盘':drives.map(diskName).join(' · ')||'磁盘';
      const degrees=drives.map(i=>s['disk'+i+'Temp']);
      value=degrees.some(finite)?degrees.map(t=>num(t,0)).join(' / '):'—';break;
    }
    case 'mediaFps':sub=finite(v)?'P99 '+num(s.mediaP99,1)+' ms':'';break;
    case 'mediaP99':sub=finite(v)?num(s.mediaFps,1)+' FPS':'';break;
    case 'audio':name=s.audioMuted===1?'输出静音':'输出音量';sub=s.micMuted===1?'麦克风静音':'';break;
    case 'mic':value=v===1?'静音':v===0?'未静音':'未知';break;
    case 'clock':name=clock(s.time,true).slice(0,5);value=clock(s.time).slice(0,w<78?5:8);break;
    case 'down':case 'up':case 'tun':case 'tunUp':
      if(v>=1024){value=num(v/1024,1);u='MiB/s'}
      sub=k==='down'?'↑ '+speed(s.up):k==='up'?'↓ '+speed(s.down):s.tun;
      break;
    case 'netTop':value=(s.netTop||'—').split(/[\s·]/)[0];break;
    case 'battery':name=s.charging?'充电中':s.batteryName||'无线设备';break;
    case 'ping':sub='±'+num(s.jitter,1)+' · '+num(s.loss)+'%';break;
    case 'proxyPing':sub='±'+num(s.proxyJitter,1)+' · '+num(s.proxyLoss)+'%';break;
    case 'workers':sub=num(s.workerCores,1)+' 核';break;
  }
  if(['cpu','cpuTemp'].includes(k)&&(s.throttled||s.cpuTemp>=88)||
     ['gpu','gpuTemp'].includes(k)&&(s.gpuThrottled||s.gpuTemp>=84)||
     ['memory','commit'].includes(k)&&(s.commit>=90||s.memory>=90)||
     k==='battery'&&finite(v)&&v<=15||k==='drives'&&v>=65||['vram','vramTemp'].includes(k)&&s.vramTemp>=96)level=2;
  const values=(model.series[k]||[]).slice(-Math.max(1,Math.ceil(slot.seconds/(range==='slow'?5:1))));
  const max=k==='vram'&&s.vramTotal>0?s.vramTotal:model.maximum[k]||Math.max(1,...values.filter(finite));
  return {name,value,unit:value==='—'?'':u,sub,level,values,max,ratio:finite(v)?Math.min(1,Math.max(0,v/max)):null};
}
function sparkline(c,d,x,y,w,h,tone){
  if(d.values.length<2||w<12)return;
  c.save();c.lineWidth=1.2;c.strokeStyle=tone;c.beginPath();
  let open=false;
  d.values.forEach((v,i)=>{
    if(!finite(v)){open=false;return}
    const a=x+i*w/(d.values.length-1),b=y+h*(1-Math.min(1,Math.max(v/d.max,0)));
    if(!open){c.moveTo(a,b);open=true}else c.lineTo(a,b);
  });
  c.stroke();c.restore();
}
function paintCell(c,t,slot,i,n,r){
  const x=r.x,w=r.width,pad=w>=90?10:w>=58?7:4;
  if(w<10)return;
  const left=x+(i?pad:Math.min(w*.18,15));
  const right=x+w-(i===n-1?Math.min(w*.18,15):pad);
  const room=Math.max(1,right-left);
  const d=slotData(slot,w);
  const badge=slot.style==='badge',tone=d.level?t.critical:i%2?t.rail:t.accent;
  if(badge||d.level)pillRect(c,x+3,4,w-6,40,11,tone,badge?.08:.10);
  const numeric=slot.style==='number',marker=badge&&room>=48;
  if(marker){pillRect(c,left,11,5,5,2.5,tone)}
  font(c,11.5);
  const titleLeft=left+(marker?11:0);
  const used=numeric?0:put(c,d.name,titleLeft,14,right-titleLeft,d.level?tone:t.secondary);
  const free=right-titleLeft-used-5;
  const above=slot.style==='spark'&&free>=25;
  if(above)sparkline(c,d,right-Math.min(42,free),8,Math.min(42,free)-1,12,tone);
  if(slot.style==='stack'&&free>=35&&d.sub){
    font(c,11);const size=c.measureText(d.sub).width;
    if(size<=free)put(c,d.sub,right-size,14,size+.5,t.secondary);
  }
  if(slot.style==='gauge'&&finite(d.ratio)){
    const top=free>=21,size=top?Math.min(40,free-3):room,y=top?12.5:42,h=top?3:1.7;
    pillRect(c,right-size,y,size,h,h/2,t.secondary,.24);
    pillRect(c,right-size,y,size*d.ratio,h,h/2,tone);
  }
  font(c,11.5);
  const u=c.measureText(d.unit).width,gap=u?['%','°C'].includes(d.unit)?2.5:4:0;
  const word=/[\u2e80-\u9fff]/.test(d.value);
  let size=0;
  for(const px of (numeric?[21.5,17.5,14,11.5]:word?[14,12.5]:[17.5,14,11.5])){
    font(c,px,px>=14);
    size=c.measureText(d.value).width;
    if(size+u+gap<=room)break;
  }
  if(!word&&u&&size+u+gap>room){put(c,'—',left,32,room,t.secondary);return}
  const pos=numeric?left+Math.max(0,(room-size-gap-u)/2):left;
  const drawn=put(c,d.value,pos,numeric?24:32,room-gap-u,d.value==='—'?t.secondary:badge||d.level?tone:t.primary);
  font(c,11.5);
  if(u>0)put(c,d.unit,pos+drawn+gap,numeric?25:33.5,u+.2,t.secondary);
  const bottom=Math.min(40,room-drawn-gap-u-5);
  if(slot.style==='spark'&&!above&&bottom>=16)sparkline(c,d,right-bottom,24,bottom-1,14,tone);
}
function paintBar(c,p,g,t){
  surface(c,g.width,48,t);
  p.slots.forEach((slot,i)=>paintCell(c,t,slot,i,p.slots.length,g.slots[i]));
}
function preview(){
  if(!previewFrame&&tab===1)previewFrame=requestAnimationFrame(()=>{
    previewFrame=0;
    if(tab!==1||dragging>=0||!model)return;
    const p=config.profiles[page],id=themeId(p.theme),t=hudColors(p),g=geometryFor(p);
    const stage=$('#preview');
    const sig=JSON.stringify([id,selected,p.slots.map(s=>s.id),g.width,g.slots]);
    if(stage.dataset.sig!==sig){
      stage.dataset.sig=sig;
      $('#capsule').innerHTML='<canvas aria-label="收起状态"></canvas>';
      stage.innerHTML='<div class="rendered '+id+'" style="width:'+g.width+'px"><canvas aria-hidden="true"></canvas>'+
        g.slots.map((r,i)=>'<button aria-label="编辑'+esc(label(p.slots[i].id))+'" class="'+(i===selected?'chosen':'')+
         '" draggable="true" data-slot="'+i+'" style="left:'+r.x+'px;width:'+r.width+'px;--tone:'+t.accent+'"></button>').join('')+'</div>';
      $('#width').textContent='收起 196 × 26 · 展开 '+g.width+' × 48 DIP';
      $('#hint').textContent='点击组件编辑，拖动排序'+(p.slots.length>9?' · 建议保留 6–9 项以获得更宽的读数区域':'');
    }
    const ratio=Math.min(3,Math.max(1,devicePixelRatio));
    paintPill(fitCanvas($('#capsule canvas'),196,26,ratio),t);
    paintBar(fitCanvas($('#preview canvas'),g.width,48,ratio),p,g,t);
  });
}
function exportPreview(){
  const p=config.profiles[page],g=geometryFor(p),w=Math.max(632,g.width+72),h=536;
  const canvas=document.createElement('canvas'),c=fitCanvas(canvas,w,h,2);
  c.fillStyle='#273649';c.fillRect(0,0,w,h);
  font(c,19,true);put(c,'Pulse 4   /   '+p.name+'   /   布局预览',34,35,w-68,'#f5f8ff');
  Object.entries(themes).forEach(([id,title],i)=>{
    const t=hudColors(p,id),y=75+i*145;
    font(c,14,true);put(c,title,36,y+13,170,'#d6e3ec');
    c.save();c.translate(w-232,y);paintPill(c,t);c.restore();
    c.save();c.translate(36,y+45);paintBar(c,p,g,t);c.restore();
  });
  downloadCanvas(canvas,'Pulse-HUD-'+Date.now()+'.png');
}

function slots(){
  const p=config.profiles[page],base='profiles.'+page+'.slots.';
  selected=Math.min(selected,p.slots.length-1);
  const choices=Object.fromEntries(Object.keys(labels).filter(id=>includeMetric(id)||p.slots.some(s=>s.id===id)).map(id=>[id,label(id)]));
  $('#slots').innerHTML=p.slots.map((w,i)=>{
    const path=base+i+'.';
    return '<div class="slot '+(selected===i?'active':'')+'" data-slot="'+i+'" draggable="true">'+
      '<button aria-label="编辑第 '+(i+1)+' 项" data-edit="'+i+'" class="grip" title="拖动调整顺序">'+icon('handle',18)+'</button>'+
      select(path+'id',choices,w.id,'第 '+(i+1)+' 项指标')+select(path+'style',styles,w.style,'第 '+(i+1)+' 项样式')+
      '<button data-move="-1" aria-label="上移" '+(i?'':'disabled')+'>'+icon('up')+'</button>'+
      '<button data-move="1" aria-label="下移" '+(i===p.slots.length-1?'disabled':'')+'>'+icon('down')+'</button>'+
      '<button data-remove="'+i+'" aria-label="移除组件" '+(p.slots.length===1?'disabled':'')+'>'+icon('cross')+'</button>'+
      (selected===i?'<div class="slot-edit">'+field('期望宽度 · DIP',input(path+'width',w.width,'number','min="80" max="320" required'))+
        field('历史窗口 · 秒',input(path+'seconds',w.seconds,'number','min="5" max="300" required'))+'</div>':'')+'</div>';
  }).join('');
  $('#slotCount').textContent=p.slots.length+' / 18';
  $('#add').disabled=p.slots.length>=18;
  preview();
}
function layoutStatus(){
  $('#layoutStatus').textContent='生效中 · '+saved.profiles[model.page].name+(saved.auto?' · 按场景切换':' · 固定布局');
}
function workshop(){
  const c=config,p=c.profiles[page],h=c.horizon,base='profiles.'+page+'.';
  const active=themeId(p.theme),t=model.themes[active];
  segment($('#profiles'),c.profiles.map(x=>x.name),page,'data-profile');
  layoutStatus();
  $('#themes').innerHTML=Object.entries(themes).map(([id,name])=>{
    const m=model.themes[id];
    return '<button data-theme="'+id+'" aria-pressed="'+(id===active)+'" class="theme '+(id===active?'sel':'')+
      '"><i style="--paper:'+m.base+';--a:'+m.accent+';--b:'+m.rail+'"></i>'+name+(id===active?icon('check',15):'')+'</button>';
  }).join('');
  $('#materials').innerHTML=[
    ['opacity','底色不透明度',.18,1,.01],['cut','圆角',0,28,1],['refraction','边缘高光',0,2,.05]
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
    check('horizon.ceilingKiss','悬停 260 ms 展开',h.ceilingKiss)+check('dodge','移开后自动收起',c.dodge)+
    check('horizon.topEdgeWheel','展开时滚轮切换布局',h.topEdgeWheel)+check('gamePassThrough','与游戏同屏时隐藏',c.gamePassThrough)+
    check('reduceMotion','减少动态效果',c.reduceMotion)+check('logging','本地记录',c.logging)+'</div>'+
    '<p class="text">单击胶囊展开，单击指标查看详情。固定展开时不会自动收起。按住速览键暂时查看读数。</p>'+
    '<h3>使用此布局的场景</h3><div class="checks">'+Object.entries(scenes).map(([id,name])=>
      '<label><input type="checkbox" data-scene="'+id+'" '+(p.scenes.includes(id)?'checked':'')+'>'+name+'</label>').join('')+'</div>'+
    '<p class="text">每个场景只使用一套布局。重新勾选会把该场景从其他布局移到这里。</p>'+
    '<h3>资源使用</h3><div class="switches">'+check('lite','轻量绘制',c.lite)+check('fullGpu','完整显卡诊断',c.fullGpu)+'</div>'+
    '<p class="text">轻量绘制适用于图形设备异常时。完整显卡诊断可能增加驱动查询和内存占用。</p>';
  $('#probes').innerHTML=field('线路 A · 系统路由',input('direct',c.direct,'text','placeholder="IPv4 或 IPv4:端口" maxlength="64"'))+
    field('线路 B · 对照或本机代理',input('proxy',c.proxy,'text','placeholder="http://127.0.0.1:7890/1.1.1.1:443" maxlength="100"'))+
    '<p class="text">留空关闭探测。IPv4 使用 ICMP，附加端口后使用 TCP。仅线路 B 的本机 HTTP 代理格式执行 CONNECT。丢失率表示探测失败比例。</p>';
  slots();
}
function formatMaterial(k,value){
  return k==='opacity'?Math.round(value*100)+'%':k==='cut'?value+' DIP':Number(value).toFixed(2);
}
function moveSlot(from,to){
  const list=config.profiles[page].slots;
  if(from<0||to<0||from>=list.length||to>=list.length||from===to)return;
  list.splice(to,0,list.splice(from,1)[0]);
  selected=to;slots();mark();
}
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
});
document.addEventListener('dragend',()=>{dragging=-1;$$('.drag').forEach(el=>el.classList.remove('drag'));preview()});
$('#workshop').addEventListener('click',e=>{
  const el=e.target.closest('button');
  if(!model)return;
  const p=config.profiles[page],slot=e.target.closest('[data-slot]');
  if(!el){
    if(slot&&!e.target.closest('input,select,label')){selected=+slot.dataset.slot;slots()}
    return;
  }
  const d=el.dataset;
  if(d.profile!=null){page=+d.profile;selected=0;workshop();return}
  if(d.theme){
    if(d.theme===themeId(p.theme))return;
    p.theme=d.theme;p.opacity=p.cut=p.refraction=-1;workshop();mark();return;
  }
  if(d.slot!=null||d.edit!=null){
    selected=+(d.slot??d.edit);slots();
    $('.slot.active').scrollIntoView({block:'nearest'});return;
  }
  if(d.move!=null){moveSlot(+slot.dataset.slot,+slot.dataset.slot+Number(d.move));return}
  if(d.remove!=null&&p.slots.length>1){
    if(+d.remove<selected)selected--;
    p.slots.splice(+d.remove,1);slots();mark();return;
  }
  switch(el.id){
    case 'useProfile':
      config.page=page;config.auto=false;workshop();mark();
      toast(dirty?'应用修改后将固定使用这套布局':'已经固定使用这套布局');break;
    case 'savePreview':exportPreview();break;
    case 'add':
      if(p.slots.length>=18)return;
      p.slots.push({id:'cpuTemp',style:'spark',width:132,seconds:60});
      selected=p.slots.length-1;slots();mark();
      $('.slot.active').scrollIntoView({block:'nearest'});break;
    case 'resetMat':p.cut=p.opacity=p.refraction=-1;workshop();mark();break;
  }
});
