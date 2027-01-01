"use strict";
// The inspector reads already-frozen pairs. Only the explicit B action changes
// the timeline. Nothing is fetched, resampled, removed or written to settings.
const PulsePairs=(()=>{
  const dialog=$('#pairInspector'),plot=$('#pairPlot'),step=$('#pairStep');
  let state=null;
  const text=(id,value)=>{$('#pair'+id).textContent=value};
  const coeff=r=>finite(r)?(Math.abs(r)<.00005?'':r<0?'−':'+')+Math.abs(r).toFixed(4):'—';
  const tickText=(n,precision)=>n===0?'0':String(+n.toPrecision(precision));
  const exactTime=t=>clock(t)+'.'+String(new Date(t).getMilliseconds()).padStart(3,'0');
  function axis(points,key,from,to,n){
    const values=points.map(p=>p[key]),lo=Math.min(...values),hi=Math.max(...values);
    const span=hi-lo;
    const relative=v=>finite(span)?(v-lo)/span:(v/2-lo/2)/(hi/2-lo/2);
    const at=v=>lo===hi?(from+to)/2:from+relative(v)*(to-from);
    // Show enough digits to separate close values. Keep the exact input
    // on the point readout, independently of the precision of the axis.
    let ticks,precision=4;
    for(;;){
      ticks=Array.from({length:lo===hi?1:n+1},(_,i)=>{
        const fraction=i/n;
        const v=i===n?hi:finite(span)?lo+span*fraction:lo*(1-fraction)+hi*fraction;
        return {at:at(v),label:tickText(v,precision)};
      });
      const distinct=new Set(ticks.map(t=>t.label)).size===ticks.length;
      if(!distinct&&precision<17){precision++;continue}
      if(n>1&&(!distinct||from<to&&ticks.some(t=>t.label.length*7.4>(to-from)/n-5))){
        n--;precision=4;continue;
      }
      break;
    }
    return {at,ticks};
  }
  function render(){
    if(!state||!dialog.open)return;
    const w=plot.clientWidth,h=plot.clientHeight;
    if(!w||!h)return;
    const {points}=state,top=14,right=w-24,bottom=h-30;
    const y=axis(points,'y',bottom,top,h<200?3:4);
    const length=Math.max(...y.ticks.map(t=>t.label.length));
    const left=Math.min(w*.35,Math.max(42,10+7*length));
    const fit=(s,max)=>s.length*7.4>max?' textLength="'+max+'" lengthAdjust="spacingAndGlyphs"':'';
    const x=axis(points,'x',left,right,w<390?2:4);
    let content='';
    for(const t of y.ticks){
      content+='<path d="M'+left+' '+t.at+'H'+right+'"/><text x="'+(left-8)+'" y="'+(t.at+4)+
        '" text-anchor="end"'+fit(t.label,left-9)+'>'+esc(t.label)+'</text>';
    }
    for(const t of x.ticks){
      const length=Math.min((right-left)/Math.max(1,x.ticks.length-1)-4,2*(left-2));
      const half=Math.min(t.label.length*3.7,length/2);
      const tx=Math.max(half+2,Math.min(w-2-half,t.at));
      content+='<path d="M'+t.at+' '+top+'V'+bottom+'"/><text x="'+tx+'" y="'+(h-7)+
        '" text-anchor="middle"'+fit(t.label,length)+'>'+esc(t.label)+'</text>';
    }
    const first=series.time[points[0].index],duration=series.time[points.at(-1).index]-first;
    const coords=points.map(p=>({x:x.at(p.x),y:y.at(p.y)}));
    for(let i=0;i<points.length;i++){
      const pct=duration>0?(series.time[points[i].index]-first)/duration*100:50;
      const {x,y}=coords[i];
      content+='<circle cx="'+x+'" cy="'+y+'" r="'+(points.length>130?2.9:3.7)+'" style="--at:'+
        Math.max(0,Math.min(100,pct)).toFixed(1)+'%"/>';
    }
    state.coords=coords;state.left=left;state.bottom=bottom;
    plot.setAttribute('viewBox','0 0 '+w+' '+h);
    plot.innerHTML=content+'<path class="pair-guide"/><circle id="pairPin" r="6.5"/>';
    marker();
  }
  function marker(){
    if(!state?.coords)return;
    const {x,y}=state.coords[state.at],pin=$('#pairPin');
    pin.setAttribute('cx',x);pin.setAttribute('cy',y);
    plot.querySelector('.pair-guide').setAttribute('d','M'+state.left+' '+y+'H'+x+'V'+state.bottom);
  }
  function select(index){
    const {points,x,y,largest,undefinedAfter,all}=state;
    state.at=Math.max(0,Math.min(index,points.length-1));
    const p=points[state.at],count=(state.at+1)+' / '+points.length;
    const time=eventReplay()?recorderTime(p.index):!archive&&range==='slow'?clock(series.time[p.index])+' 起 5 秒':exactTime(series.time[p.index]);
    const reading=(key,v)=>String(v)+' '+unit(key);
    const readX=reading(x,p.x),readY=reading(y,p.y);
    step.value=state.at;
    step.setAttribute('aria-valuetext',count+'，'+time+'，'+label(x)+' '+readX+'，'+label(y)+' '+readY);
    text('Clock',time);text('Index',count);
    text('X',readX);text('Y',readY);
    const stamp=key=>{
      const at=key==='cpuPower'?series.cpuPowerStamp?.[p.index]:series.gpuPowerStamp?.[p.index];
      const recorded=eventReplay()?rowClock(key,p.index):'';
      const record=eventReplay()?recorded?'记录 '+recorded:'取样时间未记录':'';
      const span=key==='cpuPower'?series.cpuPowerWindowMs?.[p.index]:0;
      const sensor=(key==='gpuPower'||key==='cpuPower')&&finite(at)&&at>0?'传感器 '+exactTime(at)+(span>0?' · '+span+' ms 均值':''):'';
      return [record,sensor].filter(Boolean).join('　');
    };
    text('XTime',stamp(x));text('YTime',stamp(y));
    text('Less',coeff(p.without?.r));
    const n=all.n;
    let reason=all.reason||(n<6?'逐点复算需要至少 6 组配对。':'');
    if(!reason){
      if(p.without.reason)reason='去掉此点后'+p.without.reason+'。';
      else if(largest<0)reason=undefinedAfter.length?'部分点去掉后无法计算 r。':'逐点复算的 r 无明显变化。';
      else{
        const delta=Math.abs(all.r-p.without.r);
        reason=(state.at===largest?'最大 ':'')+'|Δr| = '+(delta>0&&delta<.0001?delta.toExponential(2):delta.toFixed(4));
      }
    }
    text('Reason',reason);
    text('Announce',step.getAttribute('aria-valuetext')+'。全部配对 r '+coeff(all.r)+'，去掉此点后 r '+coeff(p.without?.r)+'。'+reason);
    const focused=document.activeElement;
    if((state.at===0&&focused===$('#pairPrev'))||(state.at===n-1&&focused===$('#pairNext')))step.focus({preventScroll:true});
    $('#pairPrev').disabled=state.at===0;
    $('#pairNext').disabled=state.at===n-1;
    $('#pairJump').disabled=p.index===activeSample();
    marker();
  }
  const resize=new ResizeObserver(render);
  function open(x,y,data,summary,exportRows){
    if(!data.points.length||dialog.open)return;
    const {points,all,largest,undefinedAfter}=data;
    const at=activeSample()<=points[0].index?0:points.length-1;
    state={...data,x,y,at,exportRows,source:series};
    text('Range',summary.source.name+' · '+summary.span+' · 有效 '+all.n+' / '+summary.total+
      (summary.interruptions?' · 中断 '+summary.interruptions+' 处':''));
    text('XName','X　'+label(x)+(unit(x)?' · '+unit(x):''));
    text('YName','Y　'+label(y)+(unit(y)?' · '+unit(y):''));
    text('All',coeff(all.r));
    step.max=points.length-1;step.disabled=points.length<2;
    $('#pairSensitive').disabled=largest<0;
    $('#pairUndefined').hidden=!undefinedAfter.length;
    text('Undefined','定位去掉后无法计算 r 的点（'+undefinedAfter.length+'）');
    plot.setAttribute('aria-label','横轴 '+label(x)+'，纵轴 '+label(y)+'。'+all.n+' 组有效配对，按时间由早到晚着色。可使用下方滑块逐点查看。');
    text('Hint',(eventReplay()?'同格读数可能来自不同秒。':!archive&&range==='slow'?'各项取 5 秒内的有效均值，来源秒可能不同。':'')+
      '点选散点，或用滑块按时间查看重叠点。逐点复算只检查单点影响，保留原始数据。相关性不能说明因果。');
    select(at);
    dialog.showModal();
    dialog.scrollTop=0;resize.observe(plot);render();
  }
  plot.addEventListener('click',e=>{
    if(!state?.coords)return;
    const box=plot.getBoundingClientRect();
    const x=(e.clientX-box.left)*plot.clientWidth/box.width,y=(e.clientY-box.top)*plot.clientHeight/box.height;
    let nearest=0,distance=Infinity;
    state.coords.forEach((p,i)=>{
      const d=(x-p.x)**2+(y-p.y)**2;
      if(d<distance){nearest=i;distance=d}
    });
    select(nearest);
  });
  step.oninput=()=>select(+step.value);
  $('#pairPrev').onclick=()=>select(state.at-1);
  $('#pairNext').onclick=()=>select(state.at+1);
  $('#pairSensitive').onclick=()=>select(state.largest);
  $('#pairUndefined').onclick=()=>{
    const {at,undefinedAfter:list}=state;
    select(list.find(i=>i>at)??list[0]);
  };
  $('#pairExport').onclick=()=>{if(state?.source===series)state.exportRows()};
  $('#pairJump').onclick=()=>{
    if(!state||state.source!==series||!paused||anchor===null)return;
    const index=state.points[state.at].index;
    dialog.close();
    selectPoint(index,true);focusChart();
  };
  dialog.addEventListener('close',()=>{
    if(dialog.open)return;
    resize.disconnect();state=null;plot.replaceChildren();
  });
  return {open};
})();
