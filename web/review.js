"use strict";
// A diagnostic replay uses the policy thread's captured samples, never the
// current desktop values or the axis of the currently open live chart.
const feedbackReview=(()=>{
  const box=$('#review'), pick=$('#reviewPick'), slider=$('#reviewSample'), chart=$('#reviewPlot');
  let records=[],record=null, samples=[], current=-1,preferNew=false;
  // The log can contain multiple decisions with the same timestamp. Match
  // the capture as well so the chosen samples and the CSV stay in sync.
  const sameCapture=(a,b)=>a===b||!!(a&&b&&a.time===b.time&&JSON.stringify(a.replay)===JSON.stringify(b.replay));
  const missing=(v,key)=>v<0||(key===1||key===2)&&v===0;
  function valid(item){
    const r=item?.replay;
    return item?.rule==='USER_CONTEXT' && typeof item.time==='string' && finite(Date.parse(item.time))
      && r?.version===1 && Array.isArray(r.points) && r.points.length>0 && r.points.length<=24
      && r.points.every((p,i,a)=>Array.isArray(p) && p.length===11 &&
        p.every(v=>Number.isInteger(v)&&v>=-1&&v<=2147483647) &&
        p[0]>=0&&p[0]<=15000&&(!i||p[0]<=a[i-1][0])&&p[9]>=0&&p[9]<=63);
  }
  // [duration in tenths of a ms, age of the end in ms]. Times may be
  // rounded by 1 ms at the start of the capture.
  function interval(pair){
    return Array.isArray(pair)&&pair.length===2&&pair.every(Number.isInteger)&&
      pair[0]>0&&pair[1]>=0&&pair[1]<=15000&&pair[0]/10+pair[1]<=15001 ? pair : null;
  }
  const relative=age=>age<50?'反馈时':'反馈前 '+num(age/1000,1)+' 秒';
  const xs=age=>Math.max(0,Math.min(100,100-age/150));
  const unit=(v,div,u)=>v<0?'缺测':num(v/div,div===1?0:1)+u;
  const metric=v=>v>0?unit(v,10,' ms'):'缺测';
  function nearest(age){
    let index=0;
    for(let i=1;i<samples.length;i++)
      if(Math.abs(samples[i][0]-age)<=Math.abs(samples[index][0]-age))index=i;
    return index;
  }
  function select(i,link=null){
    if(!record||i<0||i>=samples.length)return;
    current=i;
    const p=samples[i], flags=p[9], at=relative(p[0]);
    slider.value=i;
    $('#reviewPrev').disabled=i===0;
    $('#reviewNext').disabled=i===samples.length-1;
    slider.setAttribute('aria-valuetext',at);
    $('#reviewAt').textContent=at;
    $('#reviewIndex').textContent=(i+1)+' / '+samples.length;
    const proximity=$('#reviewGapAt');
    proximity.hidden=!link;
    if(link){
      const delta=link.end-p[0],duration=Math.abs(delta);
      const text=duration<1?'与结束时刻重合':
        '在间隔结束'+(delta>0?'后 ':'前 ')+(duration<100?duration+' ms':num(duration/1000,2)+' 秒');
      proximity.textContent=link.name+'最长间隔 '+metric(link.duration)+'。最近的采样'+text+'。';
    }else proximity.textContent='';
    for(const el of chart.querySelectorAll('[data-gap]'))el.classList.toggle('inspecting',el.dataset.gap===link?.name);
    for(const el of $('#reviewPeaks').querySelectorAll('button'))
      el.setAttribute('aria-pressed',String(el.dataset.stream===link?.name));
    const data=[
      ['播放 P99',metric(p[1])],['前台 P99',metric(p[2])],
      ['性能核',unit(p[3],10,'%')],['GPU',unit(p[4],10,'%')],
      ['内存提交',unit(p[5],10,'%')],['整机下载',p[6]>=1024?unit(p[6],1024,' MiB/s'):unit(p[6],1,' KiB/s')],
      ['新增音频中断',unit(p[7],1,' 次')],['新增绘制',unit(p[8],1,' 次')],
      ['进程调整',flags&1?'有':'无'],['悬浮条',flags&8?(flags&16?'已避让':'未避让'):'缺测']
    ];
    $('#reviewReadout').innerHTML=data.map(([k,v])=>'<div><span>'+k+'</span><b'+(v==='缺测'?' class="small"':'')+'>'+v+'</b></div>').join('')+
      '<p class="small">'+(flags&2?'检测到播放':'未确认播放')+(flags&4?' · 有受保护屏幕':'')+
      (p[10]>=0?' · 温控 G'+p[10]:'')+(flags&32?' · 近期有硬件事件':'')+'</p>';
    chart.style.setProperty('--cursor',xs(p[0])+'%');
    for(const el of chart.querySelectorAll('[data-idx]'))el.classList.toggle('picked',Number(el.dataset.idx)===i);
  }
  function lane(name,key,color,base,unit){
    const maximum=Math.max(base,...samples.map(p=>p[key]));
    const ceiling=maximum>base?Math.ceil(maximum/100)*100:base;
    let bars='', any=false;
    for(const [i,p] of samples.entries()){
      if(missing(p[key],key))continue;
      any=true;
      bars+='<i data-idx="'+i+'" style="left:'+xs(p[0])+'%;height:'+Math.min(100,p[key]/ceiling*100)+'%"></i>';
    }
    return '<div class="review-lane" style="--series:var(--'+color+')"><div>'+name+
      '<small>'+(any?'0 – '+num(ceiling/10,1)+unit:'无数据')+'</small></div>'+
      '<div class="review-rail" aria-hidden="true">'+bars+'</div></div>';
  }
  function gapLane(name,gap,tone){
    if(!gap)return '';
    const end=xs(gap[1]),start=xs(gap[1]+gap[0]/10);
    const hint=name+'最长间隔 '+metric(gap[0])+'，'+relative(gap[1])+'结束。查看附近的采样';
    return '<div class="review-lane gap-lane" style="--series:var(--'+tone+')" data-gap="'+name+'">'+
      '<span>'+name+'最长</span><div class="review-rail">'+
      '<button type="button" class="review-interval" style="right:'+(100-end)+'%;width:'+(end-start)+'%" title="'+hint+'" '+
      'data-stream="'+name+'" data-age="'+gap[1]+'" data-duration="'+gap[0]+'" aria-label="'+hint+'"></button></div></div>';
  }
  function metricCard(label,value,note,pair){
    const tag=pair?'button':'div';
    return '<'+tag+(pair?' type="button" data-stream="'+label.slice(0,2)+'" data-age="'+pair[1]+'" data-duration="'+pair[0]+'" title="跳到间隔结束附近的采样"':'')+'>'+
      '<span>'+label+(pair?' ↘':'')+'</span><strong>'+value+'</strong><small>'+note+'</small></'+tag+'>';
  }
  function peak(label,pair,note){
    const reason=typeof note==='string'&&note!=='缺测'?esc(note.slice(0,48)):'';
    const detail=pair?relative(pair[1])+'结束'+(reason?' · '+reason:''):reason||'无可核对的同源间隔';
    return metricCard(label,pair?metric(pair[0]):'缺测',detail,pair);
  }
  function load(item){
    record=item;
    samples=item.replay.points;
    pick.selectedIndex=records.indexOf(item);
    $('#latestReview').hidden=pick.selectedIndex===0;
    const media=interval(item.replay.mediaGap), front=interval(item.replay.foregroundGap);
    const audio=samples.filter(p=>p[7]>=0);
    const active=samples.filter(p=>p[9]&1).length;
    $('#reviewPeaks').innerHTML=peak('播放最长提交间隔',media,item.replay.mediaNote)+peak('前台最长提交间隔',front,item.replay.foregroundNote)+
      metricCard('进程调整',active+' / '+samples.length,'涉及调整的采样数')+
      metricCard('新增音频中断',audio.length?audio.reduce((n,p)=>n+p[7],0)+' 次':'缺测',audio.length?audio.length+' 段连续观测':'无可比较的连续读数');
    $('#reviewCount').textContent=samples.length+' 条采样';
    chart.innerHTML=gapLane('播放',media,'accent')+gapLane('前台',front,'rail')+
      lane('播放 P99',1,'accent',500,' ms')+lane('前台 P99',2,'rail',500,' ms')+
      lane('性能核',3,'purple',1000,'%')+lane('GPU',4,'aqua',1000,'%')+
      '<div class="review-axis"><span>−15 秒</span><span>−10</span><span>−5</span><span>反馈</span></div>';
    $('#reviewNotice').textContent=(media||front?'短线表示单次最长提交间隔，圆点是它的结束时刻。下方两排柱子显示各次采样的 P99。':'')+
      '暂停、切流和缓冲都可能拉长间隔，单凭这组读数无法判定原因。';
    slider.max=samples.length-1; slider.disabled=samples.length===1;
    current=-1;
    const first=$('#reviewPeaks button[data-age]');
    if(first)jump(first);
    else select(samples.length-1);
  }
  function jump(button){
    const end=Number(button.dataset.age), duration=Number(button.dataset.duration);
    select(nearest(end),{name:button.dataset.stream,end,duration});
  }
  // A deliberate choice wins over a pending jump after reporting trouble.
  box.addEventListener('input',()=>preferNew=false);
  box.addEventListener('click',()=>preferNew=false);
  pick.addEventListener('change',()=>{const entry=records[pick.selectedIndex];if(entry)load(entry)});
  slider.addEventListener('input',()=>select(Number(slider.value)));
  chart.addEventListener('click',e=>{
    const gap=e.target.closest('[data-age]');
    if(gap&&record){jump(gap);return}
    const rail=e.target.closest('.review-rail');
    if(!rail||!record)return;
    const bounds=rail.getBoundingClientRect();
    if(bounds.width>0)select(nearest(15000*(1-(e.clientX-bounds.left)/bounds.width)));
  });
  $('#reviewPeaks').addEventListener('click',e=>{
    const button=e.target.closest('[data-age]');
    if(button&&record)jump(button);
  });
  function show(item){
    if(!valid(item))return;
    preferNew=false;
    load(item);
    box.scrollIntoView({block:'start'});
    const focus=slider.disabled?pick:slider;
    focus.focus({preventScroll:true});
    const r=focus.getBoundingClientRect();
    if(r.bottom>innerHeight-12||r.top<0)focus.scrollIntoView({block:'center'});
  }
  function summary(item){
    const {points,mediaGap,foregroundGap}=item.replay;
    const field=pair=>interval(pair)?metric(pair[0]):'缺测';
    return ['反馈前 15 秒 · '+points.length+' 条采样 · '+points.filter(p=>p[9]&1).length+' 条涉及调整',
      '最长提交间隔　播放 '+field(mediaGap)+' · 前台 '+field(foregroundGap)];
  }
  function exportReplay(){
    if(!valid(record))return;
    // Age is relative to the feedback, not the timestamp of the later log write.
    const columns=['TraceTimeISO','AgeMs','MediaP99ms','ForegroundP99ms','PCorePct','GpuPct',
      'CommitPct','DownloadKiBps','AudioGlitches','Renders','Flags','ThermalStage'];
    const iso=new Date(record.time).toISOString();
    const rows=samples.map(p=>[iso,...p.map((v,i)=>missing(v,i)?'':i>0&&i<6?v/10:v)]);
    PulseResearch.downloadTable(columns,rows,'Pulse-feedback-'+Date.parse(record.time)+'.csv');
    toast('已导出反馈前 '+samples.length+' 条采样，缺测项留空');
  }
  $('#reviewCsv').onclick=exportReplay;
  $('#latestReview').onclick=()=>{if(records.length)show(records[0])};
  function advanceBy(step,button){
    select(current+step);
    if(button.disabled)(slider.disabled?pick:slider).focus({preventScroll:true});
  }
  $('#reviewPrev').onclick=e=>advanceBy(-1,e.currentTarget);
  $('#reviewNext').onclick=e=>advanceBy(1,e.currentTarget);
  return {valid,show,summary,expectNew(){preferNew=true},update(items){
    const prior=records[0],focused=box.contains(document.activeElement),next=items.filter(valid);
    if(!next.length){
      if(!box.hidden)box.hidden=true;
      records=[];record=null;samples=[];
      if(focused)$('#search').focus();
      return;
    }
    if(box.hidden)box.hidden=false;
    const unchanged=next.length===records.length&&next.every((r,i)=>sameCapture(r,records[i]));
    records=next;
    if(unchanged)return;
    const selected=records.findIndex(r=>sameCapture(r,record)),counts=new Map();
    pick.replaceChildren(...records.map((r,i)=>{
      const time=clock(r.time,true),n=(counts.get(time)||0)+1;
      counts.set(time,n);
      return new Option((i===0?'最近 · ':'')+time+(n>1?'（'+n+'）':''),r.time);
    }));
    const accepting=preferNew&&!sameCapture(prior,records[0]);
    if(accepting)preferNew=false;
    if(!accepting&&selected>=0){
      pick.selectedIndex=selected;
      $('#latestReview').hidden=selected===0;
    }else load(records[0]);
    if(focused&&document.activeElement===document.body)pick.focus();
  }};
})();

