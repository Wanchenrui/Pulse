"use strict";
window.customMetricIds=null;
const PulseResearch=(()=>{
  let proMode=false,cmdActive=0,cmdFiltered=[],pickerSelection=[];
  const researchPresets=[
    {id:'stutter',name:'卡顿溯源',ids:['fps','low','p99','dpc','cpu','gpu']},
    {id:'thermal',name:'温度与功耗',ids:['cpuTemp','cpuPower','gpuTemp','gpuPower','fan']},
    {id:'hybrid',name:'混合架构调度',ids:['pCore','eCore','workerCores','fps','p99']},
    {id:'storage',name:'存储与内存',ids:['memory','commit','available','disk1Ms','disk1Read']}
  ];
  function applyProUI(){
    document.documentElement.dataset.pro=String(proMode);
    const btn=$('#proToggle');
    btn.setAttribute('aria-pressed',String(proMode));
    btn.title=proMode?'收起研究工具':'展开实时引擎遥测和选区深度统计';
    $('#proBrainPanel').hidden=!proMode;
    $('#learning').open=proMode;
    $('#ribbonLegend').hidden=!proMode||$('#ribbon').hidden;
    const stats=$('#interval .pro-stats');
    if(stats)stats.open=proMode;
    $('#exportCsv').title=proMode?'导出当前窗口的全部指标，包括未显示的通道':'导出当前窗口中显示的曲线数据';
    if(tab===0)updateProBrain();
  }
  function setProMode(next){
    proMode=!!next;
    StudioView.persist({research:proMode});
    applyProUI();
    if(tab!==0&&proMode)go(0);
    if(proMode){
      const panel=$('#proBrainPanel');
      if(panel.getBoundingClientRect().bottom<0)panel.scrollIntoView({block:'start'});
    }
  }
  function syncCustomButton(){
    const active=Array.isArray(window.customMetricIds)&&window.customMetricIds.length>=2;
    const btn=$('#customTracksBtn');
    btn.setAttribute('aria-pressed',String(active));
    btn.textContent=active?'自选 '+window.customMetricIds.length+' 项':'自选曲线';
    for(const b of $$('#groups [data-group]')){
      const chosen=!active&&+b.dataset.group===group;
      b.classList.toggle('sel',chosen);
      b.setAttribute('aria-pressed',String(chosen));
    }
  }
  function setVital(id,value,sub,tone='',temperature='',extra=''){
    const card=$(id);
    if(card.dataset.tone!==tone)card.dataset.tone=tone;
    const reading=card.querySelector('.vital-value');
    if(temperature){
      if(!reading.lastElementChild){
        const detail=document.createElement('span');detail.className='temp';
        reading.replaceChildren(document.createTextNode(value),detail);
      }
      if(reading.firstChild.data!==value)reading.firstChild.data=value;
      setText(reading.lastElementChild,' · '+temperature);
    }else setText(reading,value);
    setText(card.querySelector('.vital-sub'),sub);
    card.dataset.hint??=card.title;
    setAttr(card,'title',[card.dataset.hint,sub].filter(Boolean).join(' · ')+extra);
  }
  // The inset uses the live ring even while the large chart is frozen.
  // X is elapsed time, not row number. Never draw through an interrupted poll.
  const sparkState=new WeakMap();
  function spark(card,id){
    const svg=$(card+' .spark'),r=model.series,times=r.time,values=r[id]||[],end=times.at(-1);
    const step=range==='slow'?5000:1000;
    const start=end-30*step,from=times.findIndex(t=>t>=start);
    const key=[model.cursor,range,from,end,id].join('/');
    const last=sparkState.get(svg);
    if(last?.key===key)return last.hint;
    const available=from<0?[]:values.slice(from).filter(finite);
    if(available.length<2||!finite(values.at(-1))){
      if(svg.childElementCount)svg.replaceChildren();
      sparkState.set(svg,{key,hint:''});
      return '';
    }
    const floor=Math.min(...available),ceiling=Math.max(...available);
    const mid=(floor+ceiling)/2,span=Math.max(ceiling-floor,id==='available'?1:15);
    let d='',x,y,open=false;
    for(let k=from;k<times.length;k++){
      const value=values[k];
      if(!finite(value)){open=false;continue}
      if(r.signals?.[k]&(1<<21)||times[k]-times[k-1]>step*1.85||times[k]<=times[k-1])open=false;
      x=(2+74*(times[k]-start)/(end-start)).toFixed(2);
      y=(13-19*(value-mid)/span).toFixed(2);
      d+=(open?'L':'M')+x+' '+y;open=true;
    }
    if(!svg.firstElementChild)svg.innerHTML='<path/><circle r="2.5"/>';
    setAttr(svg.firstElementChild,'d',d);
    setAttr(svg.lastElementChild,'cx',x);
    setAttr(svg.lastElementChild,'cy',y);
    const hint='。小图为最近 '+num((end-times[from])/1000,1)+' 秒的'+label(id)+'，独立刻度';
    sparkState.set(svg,{key,hint});
    return hint;
  }
  function updateVitals(){
    if(!model)return;
    const s=model.sample,a=aetherOf(),ready=model.tick>0;
    const warn=Math.max(s.severity||0,s.brainAlert||0);
    const alert=s.severity>0&&s.severity>=(s.brainAlert||0)?s.warning:s.brainStatus;
    const status=!connected?'连接中断':!ready?'等待采样':s.locked?'已锁屏':a.pendingCount?'正在恢复':
      a.paused?'让路已暂停':a.authority==='Blocked'?'只读保护':a.authority==='Recovering'?'正在恢复':
      a.authority==='Releasing'?'正在撤回':a.authority==='Candidate'?'等待确认':a.governorActive?'正在限速':
      a.packingCount?'后台让路中':a.shieldedCount?'内存保护中':a.authority==='Active'?'自动护航':
      settingsStale()?'配置待同步':saved.brain.dryRun?'只记录建议':'只读监看';
    const detail=!connected?'下列为上次采样':!ready?'等待完整读数':s.locked?'暂停常规采样':warn&&alert!==status?(alert||'查看上方预警'):
      a.pendingCount?'待恢复 '+a.pendingCount+' 项':a.paused?'在记录页可恢复':
      a.packingCount||a.shieldedCount?'让路 '+a.packingCount+' 项 · 保护 '+a.shieldedCount+' 项':
      a.governorActive?'作业限速 '+a.governorRatePct+'%':a.authority==='Active'?'按场景判断是否让路':
      '不调整后台进程';
    const tone=!connected||warn>=3?'crit':s.locked?'':warn||a.pendingCount?'warn':a.authority==='Active'&&!a.paused?'ok':'';
    setVital('#vitalHealth',status,detail,tone);
    const tempOk=packageReading(s,a.thermalStage).value!=='—';
    const percent=v=>ready&&finite(v)?num(v,0)+'%':'—';
    const temp=v=>ready&&finite(v)?num(v,0)+' °C':'—';
    const cpuHint=s.throttled?'已检测到热降频':finite(s.cpuPower)?'封装功耗 '+num(s.cpuPower,1)+' W':
      finite(s.pCore)&&finite(s.eCore)?'P '+percent(s.pCore)+' · E '+percent(s.eCore):tempOk?'CPU 封装温度':'温度暂不可用';
    const power=ready&&s.cpuPowerSource?'。功耗来源与采样口径　'+
      cpuPowerNote(s.cpuPower,s.cpuPowerSource,s.cpuPowerStamp,s.cpuPowerWindowMs):'';
    setVital('#vitalCpu',percent(s.cpu),ready?cpuHint:'等待传感器',
      s.throttled?'crit':tempOk&&s.cpuTemp>=90?'warn':'',ready&&tempOk?temp(s.cpuTemp):'',power+spark('#vitalCpu','cpu'));
    const hasFrames=s.foregroundFrames&&model.aether.currentFrames!==false&&s.frameCount>0&&finite(s.fps);
    const frameText=s.gpuThrottled?'已检测到热降频':hasFrames?'前台 '+num(s.fps,0)+' FPS':finite(s.mediaFps)?'播放 '+num(s.mediaFps,0)+' FPS':
      frameSourceLimited()?'帧采集受限':finite(s.gpuPower)?'功耗 '+num(s.gpuPower,1)+' W':'暂无提交帧';
    setVital('#vitalGpu',percent(s.gpu),ready?frameText:'等待传感器',
      s.gpuThrottled?'crit':finite(s.gpuTemp)&&s.gpuTemp>=84?'warn':'',ready&&finite(s.gpuTemp)?temp(s.gpuTemp):'',spark('#vitalGpu','gpu'));
    const room=finite(s.limit)&&s.limit>0&&finite(s.committed)&&s.committed>=0&&s.committed<=s.limit?s.limit-s.committed:null;
    const memTone=s.commit>=95||finite(s.available)&&s.available<1.5?'crit':
      s.commit>=90||finite(s.available)&&s.available<4?'warn':'';
    setVital('#vitalMem',ready?roomText(s.available,'物理可用'):'—','可提交 '+(ready?roomText(room,'可提交'):'—'),memTone,'',spark('#vitalMem','available'));
    $('#vitalStrip').classList.toggle('stale',!connected);
  }
  function updateProBrain(){
    if(!proMode||!model)return;
    const box=$('#proBrainPanel'),s=model.sample,a=aetherOf(),raw=model.aether;
    if(!box.childElementCount){
      const cells=[['timing','P50 / P99 · ms'],['tail','尾延迟比'],['phi','Φ 卡顿程度'],
        ['sprt','SPRT ln Λ'],['blocks','核验块'],['risk','批次风险']];
      box.innerHTML='<div class="pro-head"><b>引擎遥测</b><span id="proQuality"></span>'+
        '<button class="plain" id="proHelp" type="button" aria-haspopup="dialog">'+icon('info',15)+'读数说明</button></div>'+
        '<dl class="pro-grid">'+cells.map(([id,k])=>'<div class="pro-cell"><dt>'+k+'</dt><dd data-pro="'+id+'"></dd></div>').join('')+'</dl>'+
        '<div class="pro-kv"></div>';
      $('#proHelp').onclick=()=>$('#telemetryHelp').showModal();
    }
    // Use one coherent sample for both quantiles. The independently published
    // fast plane can already be on a different foreground window.
    const frames=s.foregroundFrames&&s.frameCount>=10&&raw.currentFrames!==false;
    const valid=frames&&finite(s.p50)&&s.p50>0&&finite(s.p99)&&s.p99>=s.p50;
    const evidence=evidenceNames[raw.frameQuality||a.evidence]||'待核对';
    const frameLabel=frames?evidence:frameSourceLimited()?'帧采集受限':raw.currentFrames===false&&s.foregroundFrames?'前台帧已失效':'样本不足';
    setText($('#proQuality'),(connected?'实时':'上次采样')+' · '+frameLabel+(frames?' · '+s.frameCount+' 个帧间隔':''));
    const cell=(id,v)=>setText(box.querySelector('[data-pro="'+id+'"]'),v);
    const blocks=raw.verifiedBlocks??s.verifiedBlocks,checking=raw.verifying??s.verifying;
    const lambda=raw.sprtLambda??s.sprtLambda,risk=raw.batchRisk??s.batchRisk;
    cell('timing',valid?num(s.p50,2)+' / '+num(s.p99,2):'—');
    cell('tail',valid?num(s.p99/s.p50,2)+'×':'—');
    cell('phi',frames&&finite(s.phiStutter)?(s.phiStutter>0&&s.phiStutter<.0005?'<0.001':s.phiStutter.toFixed(3)):'—');
    cell('sprt',(checking||blocks>0)&&finite(lambda)?lambda.toFixed(2):'—');
    cell('blocks',checking||blocks>0?num(blocks,0)+' / 47':raw.waitingBaseline?'等基线':'未核验');
    cell('risk',finite(risk)?risk.toFixed(2):'—');
    const count=raw.hasFast&&Array.isArray(raw.loads)?raw.loads.length:0;
    const active=count&&raw.parked?.length===count?raw.parked.filter(x=>x===0).length:null;
    const vel=finite(a.commitVelocity)&&finite(s.limit)&&s.limit>0?num(a.commitVelocity*s.limit*10.24,1)+' MiB/s':'—';
    const caps=a.pCoreCapMHz||a.eCoreCapMHz?(a.pCoreCapMHz||'—')+' / '+(a.eCoreCapMHz||'—')+' MHz':'未限制';
    const meta=[['提交变化',vel],['P / E 频限',caps],['未停放',active===null?'—':active+' / '+count],
      ['优先级修复',a.healedCount],['反抢占',a.antiHijackCount],['裁剪',raw.trimmedCount??'—'],['待恢复',a.pendingCount]];
    const list=box.querySelector('.pro-kv');
    if(!list.childElementCount)list.innerHTML=meta.map(([k])=>'<span>'+k+' <b></b></span>').join('');
    meta.forEach(([,value],i)=>setText(list.children[i].lastElementChild,value));
  }

  // Compare summaries, never retain a copy of telemetry or persist a baseline to disk.
  let baseline=null,showReference=false,selectedPair=null,analysisPreference=null;

  const magnitudeScale=max=>max&&(max>1e120||max<1e-120)?2**Math.min(1023,Math.floor(Math.log2(max))):1;
  function pearson(xs,ys,skip=-1){
    // Translate the origin before accumulating centered products. Small variations
    // on top of a large reading must not cancel out in a sum-of-squares formula.
    // Rescale exceptional magnitudes by a power of two. Ordinary sensor
    // readings keep their exact floating-point deltas, even at a large offset.
    let extentX=0,extentY=0;
    for(let i=0;i<xs.length;i++){
      if(i===skip||!finite(xs[i])||!finite(ys[i]))continue;
      extentX=Math.max(extentX,Math.abs(xs[i]));extentY=Math.max(extentY,Math.abs(ys[i]));
    }
    const sx=magnitudeScale(extentX),sy=magnitudeScale(extentY);
    let n=0,x0,y0,mx=0,my=0,xx=0,yy=0,xy=0;
    for(let i=0;i<xs.length;i++){
      if(i===skip)continue;
      if(!finite(xs[i])||!finite(ys[i]))continue;
      const x=xs[i]/sx,y=ys[i]/sy;
      if(!n){x0=x;y0=y}
      n++;
      const dx=(x-x0)-mx,dy=(y-y0)-my;
      mx+=dx/n;my+=dy/n;
      xx+=dx*((x-x0)-mx);yy+=dy*((y-y0)-my);xy+=dx*((y-y0)-my);
    }
    if(n<5)return {n,r:null,reason:'有效配对不足 5 组'};
    if(!finite(xx)||!finite(yy)||!finite(xy))return {n,r:null,reason:'读数超出计算范围'};
    if(!(xx>0&&yy>0))return {n,r:null,reason:'至少一项为常量'};
    const r=xy/Math.sqrt(xx)/Math.sqrt(yy);
    return finite(r)?{n,r:Math.max(-1,Math.min(1,r))}:{n,r:null,reason:'读数超出计算范围'};
  }

  function percentile(sorted,p){
    if(!sorted.length)return null;
    const idx=(sorted.length-1)*p,lo=Math.floor(idx),hi=Math.ceil(idx);
    return sorted[lo]+(sorted[hi]-sorted[lo])*(idx-lo);
  }

  function distribution(values){
    const sorted=values.filter(finite).sort((a,b)=>a-b),n=sorted.length;
    if(!n)return {n,mean:null,p95:null,sigma:null,iqr:null};
    const scale=magnitudeScale(Math.max(Math.abs(sorted[0]),Math.abs(sorted[n-1])));
    const valuesScaled=scale===1?sorted:sorted.map(v=>v/scale);
    const origin=valuesScaled[0],meanOffset=valuesScaled.reduce((sum,v)=>sum+(v-origin),0)/n;
    const variance=valuesScaled.reduce((sum,v)=>sum+((v-origin)-meanOffset)**2,0)/n;
    return {n,mean:(origin+meanOffset)*scale,p95:percentile(valuesScaled,.95)*scale,sigma:Math.sqrt(variance)*scale,
      iqr:(percentile(valuesScaled,.75)-percentile(valuesScaled,.25))*scale};
  }

  function sampleSource(){
    if(eventReplay())return {kind:'event-10s-midpoint',name:'事件回放 · 每 10 秒末次值'};
    if(archive?.game){
      const name=archive.logged?'游戏日志':archive.restored?'保存的游戏片段':'近期游戏片段';
      return {kind:archive.logged?'game-log':'game-sample',name:name+' · '+gameStepText()};
    }
    return range==='slow'?{kind:'mean-5s',name:'实时缓存 · 5 秒均值'}:{kind:'sample-1s',name:'实时缓存 · 每秒读数'};
  }

  function selectionSummary(ids,slices,lo,hi,interruptions=0){
    const source=sampleSource(),event=eventReplay();
    // Event timestamps are grid centers. Five-second means are timestamped at the start.
    const first=series.time[lo]-(event?5000:0);
    const last=series.time[hi]+(event?5000:source.kind==='mean-5s'?5000:0);
    const showDate=new Date(first).toDateString()!==new Date(last).toDateString();
    const span=clock(first,true)+' – '+clock(last,showDate);
    const rows=ids.map((id,i)=>({id,name:label(id),unit:unit(id),...distribution(slices[i])}));
    return {source,span,rows,total:hi-lo+1,interruptions};
  }

  const statNames={mean:'均值',p95:'P95',sigma:'标准差 σ',iqr:'IQR'};
  function statValue(v,id,delta=false){
    if(!finite(v))return '—';
    const d=Math.min(3,Math.max(2,digits(id)+1)),x=Math.abs(v);
    const text=x>0&&x<.0001?x.toExponential(1):num(x,x<.01?4:d);
    return (v<0?'−':delta&&v>0?'+':'')+text;
  }

  function distributionView(current){
    const compatible=baseline&&current.source.kind===baseline.source.kind;
    const matches=current.rows.map(row=>compatible&&baseline.rows.find(base=>
      base.id===row.id&&base.unit===row.unit&&base.name===row.name&&base.n>0));
    const canCompare=matches.some(Boolean);
    const baseNote=!compatible?'采样口径不同，已暂停比较。':!canCompare?'基线中没有当前通道的有效读数。':
      showReference?'下行显示基线原值。':'下行是选区减去基线的差值。百分比相减用百分点。';
    const badge=baseline?'<div><b>基线</b> '+esc(baseline.source.name)+' · '+
      esc(baseline.span)+(baseline.interruptions?' · 中断 '+baseline.interruptions+' 处':'')+'<p>'+baseNote+'</p></div><div class="analysis-actions">'+
      (canCompare?'<button type="button" data-analysis="view">'+(showReference?'看差值':'看基线值')+'</button>':'')+
      '<button type="button" data-analysis="clear">清除基线</button></div>':'';
    const rows=current.rows.map((row,i)=>{
      const base=matches[i],compare=canCompare&&base&&row.n>0;
      const counts='有效 '+row.n+'/'+current.total+(canCompare?' · 基线 '+(base?base.n+'/'+baseline.total:'—'):'');
      const cells=Object.entries(statNames).map(([stat,title])=>{
        const val=statValue(row[stat],row.id);
        const change=compare?statValue(row[stat]-base[stat],row.id,true):'—';
        const old=base?statValue(base[stat],row.id):'—';
        const detail='基线 '+old+' '+row.unit+'，差值 '+change+' '+(row.unit==='%'?'个百分点':row.unit);
        return '<div role="cell" class="stat-value" data-title="'+title+'"><span>'+val+'</span>'+
          (canCompare?'<small title="'+esc(detail)+'"><span aria-hidden="true">'+
            (showReference?old:change)+'</span><span class="sr-only">'+esc(detail)+'</span></small>':'')+'</div>';
      }).join('');
      return '<div class="stat-card" role="row"><div class="stat-name" role="rowheader"><b>'+
        '<i aria-hidden="true">'+(i+1)+'</i>'+esc(row.name)+' <span>'+esc(row.unit)+'</span></b><small>'+
        counts+'</small></div>'+cells+'</div>';
    }).join('');
    const table='<div class="pro-stats-grid" role="table" aria-label="选区内各通道的分布统计">'+
      '<div class="stat-columns" role="row"><span role="columnheader">通道</span>'+
      Object.values(statNames).map(name=>'<span role="columnheader">'+name+'</span>').join('')+'</div>'+rows+'</div>';
    return {badge,table};
  }

  // Discard missing pairs together, then keep every original index for jumps and
  // exports. Leave-one-out changes describe sensitivity, never remove data.
  function pairSamples(xs,ys,offset){
    const points=[];
    for(let k=0;k<xs.length;k++)if(finite(xs[k])&&finite(ys[k]))points.push({index:offset+k,x:xs[k],y:ys[k]});
    const x=points.map(p=>p.x),y=points.map(p=>p.y),all=pearson(x,y);
    let largest=-1,delta=1e-12;
    const undefinedAfter=[];
    if(all.r!==null&&points.length>=6){
      for(let i=0;i<points.length;i++){
        const {r}=points[i].without=pearson(x,y,i);
        if(r===null){undefinedAfter.push(i);continue}
        const diff=Math.abs(all.r-r);
        if(diff>delta){largest=i;delta=diff}
      }
    }
    return {points,all,largest,undefinedAfter};
  }

  function correlationGrid(ids,slices,summary,offset){
    const total=summary.total;
    const size=ids.length,grid=Array.from({length:size},()=>[]),names=ids.map(label);
    const cells=[];
    for(let i=0;i<size;i++)for(let j=i;j<size;j++)grid[i][j]=grid[j][i]=pearson(slices[i],slices[j]);
    const header='<div role="row" class="corr-head"><span role="columnheader">通道</span>'+
      names.map((name,i)=>'<span role="columnheader" aria-label="'+esc(name)+'" title="'+esc(name)+'">'+(i+1)+'</span>').join('')+'</div>';
    const body=grid.map((row,i)=>'<div role="row"><span role="rowheader"><i>'+(i+1)+'</i><span>'+esc(names[i])+'</span></span>'+
      row.map(({r,n,reason},j)=>{
        const value=digits=>{
          if(!finite(r))return '—';
          const abs=Math.abs(r).toFixed(digits);
          return (+abs===0?'':r<0?'−':'+')+abs;
        };
        const pair=names[i]+' × '+names[j],count='有效配对 '+n+'/'+total;
        const hint=pair+'，'+(reason||'r = '+value(4))+'，'+count;
        const tone=i===j?'self':r===null?'missing':r<0?'negative':'positive';
        const idx=cells.push({i,j,pair,count,value:value(4),reason})-1;
        return '<button type="button" role="gridcell" tabindex="-1" class="corr-item" aria-selected="false" '+
          'data-cell="'+idx+'" data-tone="'+tone+'" title="'+esc(hint)+'" aria-label="'+esc(value(2)+' n '+n+'，'+pair)+'" '+
          'aria-description="'+esc((reason||'r = '+value(4))+'，'+count)+'" '+
          'style="--weight:'+(r===null?0:(.035+.18*Math.abs(r))).toFixed(3)+'"><span>'+value(2)+'</span> '+
          '<small>n '+n+'</small></button>';
      }).join('')+'</div>').join('');
    const box=document.createElement('div');
    box.className='corr-panel';
    box.innerHTML='<h3>通道相关性 <span>皮尔逊 r</span></h3><div class="corr-key" aria-hidden="true">'+
      names.map((name,i)=>'<span><b>'+(i+1)+'</b> '+esc(name)+'</span>').join('')+'</div><div class="corr-list" role="grid" '+
      'aria-label="各通道的皮尔逊相关系数，方向键选择配对" style="--channels:'+size+'">'+header+body+'</div>'+
      '<div class="corr-read" role="status" aria-atomic="true"></div>'+
      '<div class="corr-tools"><p class="small">方向键选择配对。至少需要 5 组有效读数，常量无法计算相关系数。</p>'+
      '<button type="button" class="pair-open" aria-haspopup="dialog">查看散点</button></div>';
    const items=box.querySelectorAll('[data-cell]'),read=box.querySelector('.corr-read'),inspect=box.querySelector('.pair-open');
    const choose=(idx,focus=false)=>{
      const cell=cells[idx],{i,j,pair,count,value,reason}=cell;
      selectedPair=[ids[i],ids[j]];
      inspect.disabled=i===j||!grid[i][j].n;
      inspect.title=i===j?'请选择两个不同通道':!grid[i][j].n?'这两项没有成对的有效读数':'查看 '+pair+'，按时间定位有效配对';
      inspect.onclick=()=>{
        const data=pairSamples(slices[i],slices[j],offset);
        const exportRows=()=>{
          const indexes=data.points.map(p=>p.index);
          const csv=csvText(offset,offset+total-1,[ids[i],ids[j]],indexes);
          downloadCsv(csv,'Pulse-pairs-'+series.time[indexes[0]]+'-'+series.time[indexes.at(-1)]+'.csv');
          toast('已导出 '+indexes.length+' 组有效配对');
        };
        PulsePairs.open(ids[i],ids[j],data,summary,exportRows);
      };
      items.forEach((btn,k)=>{
        btn.tabIndex=k===idx?0:-1;
        btn.setAttribute('aria-selected',String(k===idx));
      });
      read.innerHTML='<b>'+esc(pair)+'</b><span>'+(reason||'r = '+value)+'</span><span>'+count+'</span>';
      if(focus)items[idx].focus();
    };
    const initial=cells.findIndex(c=>ids[c.i]===selectedPair?.[0]&&ids[c.j]===selectedPair?.[1]);
    const first=cells.findIndex(c=>c.i!==c.j&&!c.reason);
    choose(initial>=0?initial:first>=0?first:1);
    box.addEventListener('click',e=>{
      const button=e.target.closest('[data-cell]');
      if(button)choose(+button.dataset.cell);
    });
    box.addEventListener('keydown',e=>{
      const button=e.target.closest('[data-cell]');
      if(!button||e.altKey||e.metaKey||e.isComposing)return;
      let {i,j}=cells[+button.dataset.cell];
      if(e.key==='ArrowRight')j++;
      else if(e.key==='ArrowLeft')j--;
      else if(e.key==='ArrowUp')i--;
      else if(e.key==='ArrowDown')i++;
      else if(e.key==='Home'){j=0;if(e.ctrlKey)i=0}
      else if(e.key==='End'){j=size-1;if(e.ctrlKey)i=size-1}
      else return;
      e.preventDefault();
      if(i>=0&&i<size&&j>=0&&j<size)choose(i*size+j,true);
    });
    return box;
  }

  function appendIntervalStats(box,ids,lo,hi,interruptions=0){
    if(!box||!ids.length||hi<=lo)return;
    const details=document.createElement('details');
    details.className='pro-stats';
    details.open=analysisPreference?.mode===proMode?analysisPreference.open:proMode;
    details.innerHTML='<summary>深度统计与通道相关性</summary>';
    // Defer the secondary analysis in the daily view, especially while scrubbing.
    const build=()=>{
      if(!details.isConnected||box.hidden||details.children.length!==1)return;
      const slices=ids.map(id=>(series[id]||[]).slice(lo,hi+1));
      const current=selectionSummary(ids,slices,lo,hi,interruptions);
      const available=current.rows.some(row=>row.n);
      const context=eventReplay()?'事件按 10 秒格对齐，各项实际取样时间可能不同。':
        !archive&&range==='slow'?'每点为 5 秒内有效读数的均值。':'';
      details.insertAdjacentHTML('beforeend','<div class="analysis-tools"><div><b>'+esc(current.source.name)+'</b> · '+
        esc(current.span)+'</div><div class="analysis-actions"><button type="button" data-analysis="pin" '+
        'title="仅在本页暂存各项统计，重新选区即可对照"'+(available?'':' disabled')+'></button>'+
        '<button type="button" data-analysis="export" title="仅导出 A、B 之间未隐藏的通道">'+icon('download')+
        '选区 CSV</button></div></div><div class="baseline-info" hidden></div>'+
        '<div class="analysis-panels"><div class="distribution"></div></div>'+
        '<p class="small analysis-note">'+context+'各格等权，缺测留空。P95 和四分位距 IQR 按线性插值计算，σ 为总体标准差。'+
        '相邻统计窗口可能重叠，相关性不代表因果关系。</p>');
      const panels=details.querySelector('.analysis-panels');
      if(ids.length>1)panels.append(correlationGrid(ids,slices,current,lo));
      const render=()=>{
        const {table,badge}=distributionView(current);
        const note=details.querySelector('.baseline-info');
        details.querySelector('[data-analysis="pin"]').textContent=baseline?'替换基线':'设为基线';
        note.hidden=!badge;note.innerHTML=badge;
        details.querySelector('.distribution').innerHTML=table;
      };
      render();
      details.addEventListener('click',e=>{
        const action=e.target.closest('[data-analysis]')?.dataset.analysis;
        if(!action)return;
        if(action==='export'){saveCsv(lo,hi,ids,true);return}
        if(action==='view')showReference=!showReference;
        else {
          baseline=action==='pin'?current:null;
          showReference=false;
          toast(baseline?'基线已暂存在本页。重新选一段即可比较。':'已清除基线');
        }
        render();
        const focus=action==='view'?'view':available?'pin':'export';
        details.querySelector('[data-analysis="'+focus+'"]').focus({preventScroll:true});
      });
    };
    details.addEventListener('toggle',()=>{
      if(!details.isConnected)return;
      analysisPreference={mode:proMode,open:details.open};
      if(details.open)build();
    });
    box.append(details);
    if(details.open)build();
  }

  function csvCell(value){
    if(typeof value==='number')return finite(value)?String(value):'';
    // Metric labels may include a machine-provided volume name. Keep these
    // cells textual in spreadsheet applications without altering numeric data.
    let s=String(value??'');
    if(/^\s*[=+\-@]|^[\t\n\r]/.test(s))s="'"+s;
    return /[",\n\r]/.test(s)?'"'+s.replaceAll('"','""')+'"':s;
  }

  function csvText(lo,hi,cols,indexes=null){
    const source=sampleSource(),event=eventReplay();
    const header=['TimeISO','TimeLocal',...cols.map(k=>label(k)+(unit(k)?' ('+unit(k)+')':'')),
      'CommitHeadroomGiB','SignalMask','SampleKind'];
    // The commit timestamp is also the time of the recorded signal bits.
    // Do not add a second commitTimeISO column differing only in case.
    const timed=event?cols.filter(k=>k!=='commit'):[];
    if(event)header.push('CommitTimeISO',...timed.map(k=>k+'TimeISO'));
    const power=cols.includes('gpuPower')&&Array.isArray(series.gpuPowerStamp);
    if(power)header.push('GpuPowerSensorISO');
    const cpu=cols.includes('cpuPower')&&Array.isArray(series.cpuPowerStamp);
    if(cpu)header.push('CpuPowerSensorISO','CpuPowerWindowMs','CpuPowerSource');
    const lines=[header.map(csvCell).join(',')];
    const iso=t=>finite(t)&&Math.abs(t)<=8.64e15?new Date(t).toISOString():'';
    for(let k=0;k<(indexes?indexes.length:hi-lo+1);k++){
      const i=indexes?indexes[k]:lo+k,t=series.time[i],stamp=iso(t);
      const local=stamp?iso(t-new Date(t).getTimezoneOffset()*60000).slice(0,-1).replace('T',' '):'';
      const row=[stamp,local,...cols.map(k=>finite(series[k]?.[i])?series[k][i]:'')];
      row.push(finite(series.room?.[i])?series.room[i]:'',Number.isInteger(series.signals?.[i])?series.signals[i]:'',source.kind);
      if(event){
        row.push(iso(series.commitStamp?.[i]));
        for(const k of timed){
          const delta=archive.offsetMs?.[k]?.[i];
          row.push(stamp&&finite(series[k]?.[i])&&Number.isInteger(delta)&&delta>=0&&delta<10000?iso(t-5000+delta):'');
        }
      }
      if(power){
        const at=series.gpuPowerStamp[i];
        row.push(finite(series.gpuPower?.[i])&&at>0?iso(at):'');
      }
      if(cpu){
        const stamp=series.cpuPowerStamp[i],span=series.cpuPowerWindowMs?.[i];
        const valid=finite(series.cpuPower?.[i])&&stamp>0;
        row.push(valid?iso(stamp):'',valid&&span>0?span:'',valid?series.cpuPowerSource?.[i]:'');
      }
      lines.push(row.map(csvCell).join(','));
    }
    return '\uFEFF'+lines.join('\r\n');
  }

  function downloadCsv(text,filename){
    const blob=new Blob([text],{type:'text/csv;charset=utf-8'});
    const url=URL.createObjectURL(blob),a=document.createElement('a');
    a.href=url;a.download=filename;a.click();
    setTimeout(()=>URL.revokeObjectURL(url),15000);
  }
  function downloadTable(columns,rows,filename){
    downloadCsv('\uFEFF'+[columns,...rows].map(row=>row.map(csvCell).join(',')).join('\r\n'),filename);
  }
  function saveCsv(lo,hi,cols,selection){
    if(!cols.length||lo<0||hi<lo||hi>=series.time.length)return toast('当前没有可导出的采样数据');
    const prefix=selection?'selection-'+series.time[lo]+'-':proMode?'full-':'';
    downloadCsv(csvText(lo,hi,cols),'Pulse-data-'+prefix+(series.time[hi]||Date.now())+'.csv');
    toast('已导出'+(selection?'选区':'窗口')+' '+(hi-lo+1)+' 条采样 · '+cols.length+' 项指标');
  }

  function exportCsv(){
    if(!series?.time?.length)return toast('当前没有可导出的采样数据');
    const [lo,hi]=frameLimits();
    const cols=proMode?Object.keys(labels).filter(k=>Array.isArray(series[k])&&series[k].length===series.time.length):
      keys().filter(id=>!muted.has(id));
    saveCsv(lo,hi,cols,false);
  }


  const known=id=>metricIds.some(row=>row.includes(id))&&hasOwn(labels,id);
  const eligible=id=>known(id)&&includeMetric(id);
  const listFor=items=>[...new Set(items.filter(eligible))].slice(0,6);
  const chosenLabel=id=>label(id)+(unit(id)?' · '+unit(id):'');
  const words=q=>q.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean);
  function favoriteIndex(){
    return StudioView.options.favoriteTracks.findIndex(set=>set.join()===pickerSelection.join());
  }
  function renderFavorites(){
    const sets=StudioView.options.favoriteTracks,box=$('#savedTrackSets');
    box.hidden=!sets.length;
    box.innerHTML=sets.map((set,i)=>{
      const full=set.map(label).join('、'),prefix=set.slice(0,2).map(label).join(' / ');
      const text=prefix+(set.length>2?' 等 '+set.length+' 项':'');
      return '<button type="button" data-favorite="'+i+'" title="'+esc(full)+'" aria-description="'+esc(full)+'">'+
        '<b>'+(i+1)+'</b><span>'+esc(text)+'</span></button>';
    }).join('');
  }
  function refreshFavorites(message){
    if(!$('#customTracks').open)return;
    const focused=$('#savedTrackSets').contains(document.activeElement);
    renderFavorites();updatePickerState(message);
    if(focused)$('#metricSearch').focus({preventScroll:true});
  }
  async function toggleFavorite(){
    const button=$('#favoriteTracks'),remove=favoriteIndex()>=0,set=[...pickerSelection];
    if(button.hasAttribute('aria-busy')||set.length<2)return;
    button.setAttribute('aria-busy','true');
    setText($('#customCount'),'正在保存收藏…');
    // Only the installed list can tell whether another page has freed a slot.
    const saved=await StudioView.persist({},remove?{removeFavorite:set}:{addFavorite:set});
    button.removeAttribute('aria-busy');
    if(!$('#customTracks').open||set.join()!==pickerSelection.join())return;
    const count=StudioView.options.favoriteTracks.length;
    updatePickerState(saved?(remove?'已取消收藏，曲线仍在':'已收藏 · '+count+' / 3'):
      !remove&&count>=3?'已收藏 3 组。请先选中一组，取消收藏。':'收藏未写入，请核对已保存的组合');
  }
  function chooseFavorite(set){
    if(!set)return;
    // A temporarily missing drive must not silently change the saved set.
    // Keep all of its IDs so the user can inspect or remove the favorite.
    pickerSelection=[...set];
    $('#metricSearch').value='';$('#onlyAvailable').checked=false;
    updatePickerState();filterMetrics();
  }
  let pickerDisks=[];
  const driveKey=n=>[diskPresent(n),diskName(n)].join('|');
  function renderPicker(){
    pickerDisks=[null,driveKey(1),driveKey(2)];
    renderFavorites();
    $('#customPresetRow').innerHTML=researchPresets.map(p=>
      '<button type="button" data-research-preset="'+p.id+'" title="'+esc(listFor(p.ids).map(label).join('、'))+'">'+esc(p.name)+'</button>').join('');
    const picker=$('#customMetricPicker');
    const [start,end]=frameLimits();
    picker.innerHTML=domains.map((name,i)=>{
      const ids=metricIds[i].filter(eligible);
      if(!ids.length)return '';
      return '<div class="metric-group"><h3>'+esc(name)+'</h3><div class="metric-chips">'+ids.map(id=>{
        const exists=series[id]?.slice(start,end+1).some(finite);
        const text=[id,label(id),unit(id),labels[id],name].join(' ').toLocaleLowerCase();
        return '<button type="button" class="metric-chip" data-pick-metric="'+id+'" data-search="'+esc(text)+'" '+
          'data-sampled="'+!!exists+'" title="'+esc(chosenLabel(id)+' · '+id+(exists?'':' · 当前窗口暂无读数'))+'">'+
          esc(label(id))+(exists?'':'<span class="sr-only">，暂无读数</span>')+'</button>';
      }).join('')+'</div></div>';
    }).join('')+'<p class="small" id="noMetrics" role="status" hidden>没有匹配的指标。试试其他名称或取消读数筛选。</p>';
    updatePickerState();
    filterMetrics();
  }
  function filterMetrics(){
    const terms=words($('#metricSearch').value),only=$('#onlyAvailable').checked;
    let shown=0;
    for(const b of $$('#customMetricPicker [data-pick-metric]')){
      b.hidden=only&&b.dataset.sampled!=='true'||!terms.every(s=>b.dataset.search.includes(s));
      if(!b.hidden)shown++;
    }
    for(const group of $$('.metric-group'))group.hidden=!group.querySelector('[data-pick-metric]:not([hidden])');
    $('#noMetrics').hidden=shown>0;
    $('#customMetricPicker').scrollTop=0;
  }
  function updatePickerState(message=''){
    const count=pickerSelection.length;
    const favorite=favoriteIndex(),missing=pickerSelection.some(id=>!eligible(id));
    $('#customCount').textContent=message||(missing?'设备映射已变化，请移除不可用项':count+' / 6'+(count<2?'，至少选 2 项':''));
    $('#applyCustomTracks').disabled=missing||count<2||count>6;
    const star=$('#favoriteTracks');
    star.setAttribute('aria-pressed',String(favorite>=0));
    star.disabled=favorite<0&&(count<2||missing);
    star.title=favorite>=0?'取消收藏，保留当前所选曲线':'在本机收藏这组指标和顺序，最多 3 组';
    setText(star.querySelector('span'),favorite>=0?'取消收藏':'收藏组合');
    for(const b of $$('#savedTrackSets button'))b.setAttribute('aria-pressed',String(+b.dataset.favorite===favorite));
    $('#clearTracks').disabled=!count;
    $$('#customMetricPicker [data-pick-metric]').forEach(b=>{
      const on=pickerSelection.includes(b.dataset.pickMetric);
      b.setAttribute('aria-pressed',String(on));
      b.setAttribute('aria-disabled',String(!on&&count>=6));
    });
    for(const preset of researchPresets){
      const ids=listFor(preset.ids),b=$('[data-research-preset="'+preset.id+'"]');
      b.setAttribute('aria-pressed',String(pickerSelection.join()===ids.join()));b.disabled=ids.length<2;
    }
    const ctrl=(dir,id,label,disabled)=>'<button type="button" data-choice="'+dir+'" title="'+esc(label)+'" aria-label="'+
      esc(label)+'"'+(disabled?' aria-disabled="true" tabindex="-1"':'')+'>'+icon(dir,13)+'</button>';
    $('#chosenTracks').innerHTML=pickerSelection.map((id,i)=>{
      const name=label(id)+(eligible(id)?'':'（不可用）');
      return '<div data-chosen="'+id+'"><span tabindex="-1" title="'+esc(chosenLabel(id))+'"><b>'+(i+1)+'</b> '+esc(name)+'</span>'+
        ctrl('left',id,'前移'+name,i===0)+ctrl('right',id,'后移'+name,i===count-1)+ctrl('cross',id,'移除'+name,false)+'</div>';
    }).join('')||'<span class="small">选择一个组合或下方的指标，圆点表示当前窗口有读数。</span>';
  }
  function changeOrder(id,dir){
    const i=pickerSelection.indexOf(id);
    if(i<0)return;
    const k=i+(dir==='left'?-1:1);
    if(dir==='cross')pickerSelection.splice(i,1);
    else if(k>=0&&k<pickerSelection.length)[pickerSelection[i],pickerSelection[k]]=[pickerSelection[k],pickerSelection[i]];
    else return;
    updatePickerState();
    const next=dir==='cross'?pickerSelection[Math.min(i,pickerSelection.length-1)]:id;
    const row=$('[data-chosen="'+next+'"]');
    // A repeated Enter at the boundary must never turn a move into a remove.
    // Focus the non-action label after removal, even if the key is held.
    const focus=row?.querySelector(dir==='cross'?'span':'[data-choice="'+dir+'"]')||$('#metricSearch');
    focus.focus({preventScroll:true});
    const r=focus.getBoundingClientRect(),d=$('#customTracks').getBoundingClientRect();
    if(r.top<d.top+54||r.bottom>d.bottom-88)focus.scrollIntoView({block:'center'});
  }
  function openCustomTracks(){
    const d=$('#customTracks');
    if(!model||d.open)return;
    const last=StudioView.options.tracks.filter(known);
    pickerSelection=window.customMetricIds?window.customMetricIds.filter(known):last.length>=2?last:listFor(keys()).slice(0,4);
    $('#metricSearch').value='';$('#onlyAvailable').checked=false;
    $('#rememberTracks').checked=StudioView.options.restoreTracks;
    renderPicker();d.showModal();d.scrollTop=0;$('#customMetricPicker').scrollTop=0;
    $('#metricSearch').focus({preventScroll:true});
  }
  function applyCustomList(ids,remember=null){
    const chosen=listFor(ids);
    if(chosen.length<2)return;
    replaySerial++;
    if(remember===null)StudioView.manual();
    else StudioView.persist({tracks:chosen,restoreTracks:remember,followScene:false});
    window.customMetricIds=chosen;
    domain=Math.max(0,metricIds.findIndex(items=>items.includes(chosen[0])));
    $('#domain').value=domain;
    muted.clear();markX=null;
    syncCustomButton();StudioView.updateFollow();
    if(tab!==0)go(0);else draw();
  }
  function vitalAction(kind){
    if(kind==='health'){StudioGuide.open('guideNow');return}
    if(kind==='memory')changeGroup(7,true);
    else{
      const gpu=['gpu','gpuTemp','fps','p99','mediaFps','mediaP99','gpuPower','vram','gpuMHz','nvDec','nvEnc'];
      const cpu=['cpu','cpuTemp','cpuPower','pCore','eCore','cpuMHz'];
      const candidates=kind==='cpu'?cpu:gpu;
      const [from,to]=frameLimits();
      const sampled=id=>series[id]?.slice(from,to+1).some(finite);
      const available=candidates.filter(sampled);
      if(!available.length){
        const what=kind==='cpu'?'处理器':'显卡和画面提交';
        const limitation=!paused&&kind==='gpu'&&frameSourceLimited()?'前台帧采集受限。':'';
        return toast(limitation+'当前范围暂无'+what+'读数，已保留原曲线。');
      }
      if(available.length===1){
        const companion=['cpu','gpu','memory','commit'].find(k=>k!==available[0]&&sampled(k));
        if(!companion)return toast('当前只有一项可用读数，已保留原曲线。');
        available.push(companion);
      }
      applyCustomList(available.slice(0,kind==='cpu'&&available.includes('cpuPower')?5:4));
    }
    focusChart();
  }
  function pickerClick(e){
    if(e.target.closest('#favoriteTracks,#applyCustomTracks')){
      const changed=pickerSelection.some(id=>{
        const slot=/^disk([12])/.exec(id)?.[1];
        return slot&&pickerDisks[slot]!==driveKey(+slot);
      });
      if(changed){
        renderPicker();
        updatePickerState('盘符已更新，请核对所选磁盘');
        $('#chosenTracks').scrollIntoView({block:'nearest'});
        return;
      }
    }
    if(e.target.closest('#favoriteTracks')){toggleFavorite();return}
    const favorite=e.target.closest('[data-favorite]');
    if(favorite){chooseFavorite(StudioView.options.favoriteTracks[+favorite.dataset.favorite]);return}
    const pre=e.target.closest('[data-research-preset]');
    if(pre){
      const found=researchPresets.find(p=>p.id===pre.dataset.researchPreset);
      if(found){
        pickerSelection=listFor(found.ids);$('#metricSearch').value='';$('#onlyAvailable').checked=false;
        updatePickerState();filterMetrics();
      }
      return;
    }
    const order=e.target.closest('[data-choice]');
    if(order){changeOrder(order.closest('[data-chosen]').dataset.chosen,order.dataset.choice);return}
    const chip=e.target.closest('[data-pick-metric]');
    if(chip){
      const id=chip.dataset.pickMetric;
      if(pickerSelection.includes(id))pickerSelection=pickerSelection.filter(x=>x!==id);
      else if(pickerSelection.length<6)pickerSelection.push(id);
      else return updatePickerState('已满 6 项，请先移除一项');
      updatePickerState();return;
    }
    if(e.target.id==='clearTracks'){pickerSelection=[];updatePickerState();$('#metricSearch').focus();return}
    if(e.target.id==='applyCustomTracks'){
      if(pickerSelection.some(id=>!eligible(id)))return updatePickerState();
      const remember=$('#rememberTracks').checked;
      $('#customTracks').close();applyCustomList(pickerSelection,remember);focusChart();
    }else if(e.target.id==='resetCustomTracks'){
      if(StudioView.options.restoreTracks)StudioView.persist({restoreTracks:false});
      $('#customTracks').close();
      if(tab!==0)go(0);
      changeGroup(group,true);focusChart();
    }
  }

  function commands(query){
    const monitor=fn=>()=>{if(tab!==0)go(0);return fn()};
    const {recentCommands,favoriteTracks}=StudioView.options;
    const list=[
      ['live','监看主页','实时趋势与决策','live monitor','waveform',()=>{go(0);window.scrollTo(0,0)}],
      ['layout','悬浮条工坊','布局、主题与预览','hud bar workshop','monitor',()=>go(1)],
      ['pill','简洁双栏','选择收起时的左右读数','悬浮条 状态栏 小条 两栏 胶囊 pill compact hud','monitor',()=>{
        go(1);
        if(tab!==1)return;
        $('#pillEditor').scrollIntoView({block:'center'});$('#pillLeft').focus({preventScroll:true});
      }],
      ['thermal','温度与功耗','对照处理器与显卡的温度和功耗','cpu gpu 封装 RAPL PawnIO power','waveform',monitor(()=>{
        applyCustomList(researchPresets.find(p=>p.id==='thermal').ids);focusChart();
      })],
      ['policy','调度策略','预设、开关与规则','rules brain policy','sliders',()=>go(2)],
      ['logs','决策记录','卡顿回看与调度明细','audit log history','activity',()=>go(3)],
      ['filter','搜索调度明细','按场景、时段和关键词筛选','find audit 搜索记录','search',findRecords],
      ['updates','版本与更新','查看版本状态','update version','download',()=>go(4)],
      ['recent','回看 30 秒','选区分析，不改变调度','recent 刚才 卡顿','history',monitor(recentWindow)],
      ['follow',StudioView.options.followScene?'停止跟随场景':'自动跟随场景','自动切换图表分组','auto follow','auto',
        monitor(()=>{
          // Closing the palette restores the old focus. A focused group or
          // track intentionally blocks automatic changes while being edited.
          $('#followScene').focus();
          StudioView.setFollow(!StudioView.options.followScene);
        })],
      ['pro',proMode?'收起专业研究视图':'展开专业研究视图','SPRT 与深度统计','pro research mode','inspect',()=>setProMode(!proMode)],
      ['custom','自选研究曲线','组合 2–6 条指标','custom tracks compare','sliders',openCustomTracks],
      ['pause',paused?'回到实时采样':'定格当前读数','空格','pause freeze resume','pause',monitor(()=>{pause(!paused);focusChart()})],
      ['game','回看上次游戏','帧率与余量峰值','lastgame replay','history',monitor(replayGame)],
      ['samples','采样数据表','按时间或读数查找曲线中的采样','samples table 缺测 信号','table',monitor(openSamples)],
      ['charges','按程序查看内存','私有提交与驻留快照','memory charge program','memory',monitor(openCharges)],
      ['trial','试算自定义规则','用最近 300 次采样回测','trial simulate rule','sliders',()=>{go(2);if(tab===2)openTrial(-1)}],
      ['theme',document.documentElement.dataset.night==='true'?'切换为日间浅色':'切换为夜间深色','控制台外观','theme dark light night paper','theme',()=>$('#paper').click()],
      ['system','跟随系统明暗','自动适配 Windows 外观','theme system auto','monitor',()=>StudioView.setAppearance('system')],
      ['png','导出曲线图片 (PNG)','包含选区和统计','export png chart','download',monitor(saveChart)],
      ['csv','导出原始数据 (CSV)',proMode?'窗口内全部指标':'窗口内显示的指标','export csv data','table',monitor(exportCsv)],
      ['guide','使用指南','快速上手','help guide 帮助 入门','help',()=>StudioGuide.open()],
      ['explain','运行解读','查看当前读数和调度判断的依据','状态 健康 诊断','shield',()=>StudioGuide.open('guideNow')],
      ['keys','查看键盘与鼠标操作','快捷键参考','shortcuts keys help','info',()=>StudioGuide.open('keyList')],
      [null,'报告刚才卡了','撤回让路并暂停 30 分钟','stutter feedback lag','warning',async()=>{
        const ready=model.tick>0;
        const info=ready?'记录前 15 秒的可用读数，撤回让路并暂停 30 分钟。只想查看走势时，可选择“回看 30 秒”。':
          '尚无可回看的采样，仍可撤回让路并暂停 30 分钟。';
        if(await ask(info,'报告刚才卡了',ready?'报告并暂停':'撤回并暂停'))$('#report').click();
      }]
    ];
    Object.keys(groups).forEach((name,i)=>list.push(['group:'+i,'曲线组 · '+name,'监看页','group '+name,'waveform',monitor(()=>{changeGroup(i,true);focusChart()})]));
    favoriteTracks.forEach((set,i)=>{
      const title='收藏组合 '+(i+1);
      list.push([null,title,set.map(label).join('、'),'我的组合 favorite '+set.join(' '),'star',()=>{
        openCustomTracks();chooseFavorite(set);
      }]);
    });
    for(const id of metricIds.flat().filter(eligible)){
      if(!query&&!recentCommands.includes('metric:'+id))continue;
      const caption=label(id);
      list.push(['metric:'+id,caption,'在自选曲线中查找',id+' '+unit(id)+' '+labels[id],'search',()=>{
        openCustomTracks();$('#metricSearch').value=id;filterMetrics();$('#metricSearch').select();
      }]);
    }
    // Resolve a stored ID against today's available commands. A search always
    // keeps its match ranking, independent of the empty-query shortcut order.
    if(!query&&recentCommands.length){
      const order=id=>{const i=recentCommands.indexOf(id);return i<0?recentCommands.length:i};
      list.sort((a,b)=>order(a[0])-order(b[0]));
    }
    return list.map(([id,title,sub,alias,name,run])=>({id,title,sub,alias,name,run}));
  }
  function renderCmdList(){
    const q=$('#cmdInput').value.trim().toLocaleLowerCase(),terms=words(q),box=$('#cmdList');
    const rank=({title,sub,alias})=>{
      const name=title.toLocaleLowerCase(),all=(title+' '+sub+' '+alias).toLocaleLowerCase();
      if(!terms.every(t=>all.includes(t)))return -1;
      return !q?0:name===q?4:name.startsWith(q)?3:name.includes(q)?2:1;
    };
    cmdFiltered=commands(q).map(item=>({item,n:rank(item)})).filter(x=>x.n>=0).sort((a,b)=>b.n-a.n).map(x=>x.item);
    cmdActive=0;box.scrollTop=0;
    const {recentCommands}=StudioView.options;
    $('#clearRecent').hidden=!!q||!recentCommands.length;
    setText($('#cmdCount'),cmdFiltered.length+' 项');
    $('#cmdInput').removeAttribute('aria-activedescendant');
    if(!cmdFiltered.length){box.innerHTML='<div class="cmd-empty">没有匹配项，试试“内存”或“P99”。</div>';return}
    box.innerHTML=cmdFiltered.map(({id,title,sub,name},i)=>{
      const recent=!q&&recentCommands.includes(id);
      return '<button type="button" id="cmdOption'+i+'" class="cmd-item" tabindex="-1" role="option" data-cmd-idx="'+i+'" aria-selected="'+(i===0)+'">'+
        '<span>'+icon(name,16)+esc(title)+'</span><small>'+esc(recent?'最近使用 · '+sub:sub)+'</small></button>';
    }).join('');
    $('#cmdInput').setAttribute('aria-activedescendant','cmdOption0');
  }
  function openPalette(){
    const d=$('#commandPalette');
    if(d.open){d.close();return}
    if(!model||saving||$('dialog[open]'))return;
    $('#cmdInput').value='';renderCmdList();
    if(document.activeElement===document.body)$('#cmdTrigger').focus({preventScroll:true});
    d.showModal();$('#cmdInput').focus();$('#cmdList').scrollTop=0;
  }
  function moveCmd(next,scroll=true){
    if(!cmdFiltered.length)return;
    $('#cmdOption'+cmdActive)?.setAttribute('aria-selected','false');
    cmdActive=(next+cmdFiltered.length)%cmdFiltered.length;
    const el=$('#cmdOption'+cmdActive);
    el.setAttribute('aria-selected','true');
    $('#cmdInput').setAttribute('aria-activedescendant',el.id);
    if(scroll)el.scrollIntoView({block:'nearest'});
  }
  async function runCmd(idx){
    const item=cmdFiltered[idx];
    if(!item)return;
    $('#commandPalette').close();
    try{
      const result=item.run();
      // Only remember fixed presentation IDs. Feedback, raw queries and
      // mutable favorite positions never become a one-key default action.
      // A repeated local selection may follow a different command or a clear
      // in another window. Let the controller compare the latest list.
      if(item.id)StudioView.persist({},{rememberCommand:item.id});
      await result;
    }catch(err){toast(err.message)}
  }
  function initDialogLightDismiss(){
    if('closedBy' in HTMLDialogElement.prototype)return;
    for(const d of $$('dialog[closedby="any"]')){
      d.addEventListener('click',e=>{
        if(e.target!==d)return;
        const r=d.getBoundingClientRect();
        if(e.clientX>=r.left&&e.clientX<=r.right&&e.clientY>=r.top&&e.clientY<=r.bottom)return;
        d.close();
      });
    }
  }
  let wired=false;
  function init(){
    proMode=StudioView.options.research;
    if(!wired){
      wired=true;initDialogLightDismiss();
      $('#proToggle').onclick=()=>setProMode(!proMode);
      $('#cmdTrigger').onclick=openPalette;
      $('#clearRecent').onclick=async()=>{
        const button=$('#clearRecent');
        if(button.hasAttribute('aria-busy'))return;
        button.setAttribute('aria-busy','true');
        $('#cmdInput').focus();
        setText($('#cmdCount'),'正在清空…');
        const saved=await StudioView.persist({},{recentCommands:[]});
        button.removeAttribute('aria-busy');
        if(!$('#commandPalette').open||$('#cmdInput').value)return;
        renderCmdList();
        setText($('#cmdCount'),saved?'已清空最近命令':'清空失败，已保留记录');
      };
      $('#exportCsv').onclick=exportCsv;
      $('#customTracksBtn').onclick=openCustomTracks;
      $('#vitalStrip').onclick=e=>{
        const card=e.target.closest('[data-vital]');
        if(card)vitalAction(card.dataset.vital);
      };
      // Edge consumes the first Escape in a nonempty type=search input.
      // The palette and the picker each promise a single Escape to close.
      for(const input of [$('#cmdInput'),$('#metricSearch')]){
        input.addEventListener('keydown',e=>{
          if(e.key==='Escape'&&!e.isComposing&&e.keyCode!==229){
            e.preventDefault();e.stopPropagation();input.closest('dialog').close();
          }
        });
      }
      $('#cmdInput').oninput=renderCmdList;
      $('#cmdInput').onkeydown=e=>{
        if(e.isComposing||e.keyCode===229)return;
        if(e.key==='ArrowDown'||e.key==='ArrowUp'){e.preventDefault();moveCmd(cmdActive+(e.key==='ArrowDown'?1:-1))}
        else if(e.key==='Enter'){e.preventDefault();if(!e.repeat)runCmd(cmdActive)}
      };
      $('#cmdList').onpointermove=e=>{
        const b=e.target.closest('[data-cmd-idx]');
        if(b&&e.pointerType==='mouse'&&+b.dataset.cmdIdx!==cmdActive)moveCmd(+b.dataset.cmdIdx,false);
      };
      $('#cmdList').onclick=e=>{
        const b=e.target.closest('[data-cmd-idx]');
        if(b)runCmd(+b.dataset.cmdIdx);
      };
      $('#customTracks').onclick=pickerClick;
      $('#metricSearch').oninput=filterMetrics;
      $('#onlyAvailable').onchange=filterMetrics;
      $('#chosenTracks').onkeydown=e=>{
        const row=e.target.closest('[data-chosen]');
        if(!row||!e.altKey||!['ArrowLeft','ArrowRight'].includes(e.key))return;
        e.preventDefault();changeOrder(row.dataset.chosen,e.key==='ArrowLeft'?'left':'right');
      };
      document.addEventListener('keydown',e=>{
        if(!e.defaultPrevented&&(e.ctrlKey||e.metaKey)&&!e.altKey&&e.key.toLowerCase()==='k'&&!e.isComposing&&e.keyCode!==229){
          e.preventDefault();if(!e.repeat)openPalette();
        }
      });
    }
    applyProUI();syncCustomButton();
  }
  return {init,updateVitals,updateProBrain,appendIntervalStats,syncCustomButton,exportCsv,downloadTable,sampleSource,refreshFavorites};
})();
window.PulseResearch=PulseResearch;
