'use strict';
// All changes are to a paused clone of the synthetic series. Never open the
// inspector on a live recording or read an OS clipboard during this test.
module.exports=async function pairs({p,check,ok,click,key,cleanShot,csv,resize}){
  await check(()=>model.testing&&!paused&&document.documentElement.dataset.pro==='true','pair tests start on a fresh research chart');
  const original=p.viewportSize();
  const sample=async kind=>p.evaluate(kind=>{
    if(paused)pause(false);
    selectPoint(48);
    const start=90;
    const ys=kind==='constant'?[2,2,2,2,2,3]:kind==='empty'?[null,null,null,null,null,null]:
      kind==='one'?[null,null,0,null,null,null]:kind==='micro'?[0,1,2,3,4,5].map(n=>90.99999666213989+n*4/167772.16):
      [1,null,3,4,null,6,7,8,9,0];
    const xs=kind==='constant'?[1,1,1,1,1,2]:ys.map((_,i)=>i+1);
    const end=start+xs.length-1;
    xs.forEach((x,j)=>{
      series.cpu[start+j]=x;series.gpu[start+j]=ys[j];
      if(kind==='sparse'&&j===5)series.signals[start+j]|=1<<21;
    });
    anchor=end;selectPoint(start);
    $('.pro-stats').open=true;
  },kind);
  const choose=async kind=>{
    await sample(kind);
    await click('.corr-item[data-cell="1"]');
  };
  try{
    await choose('sparse');
    await click('.pair-open');
    await check(()=>$('#pairInspector').open&&$$('#pairPlot circle:not(#pairPin)').length===8&&
      $('#pairRange').innerText.includes('有效 8 / 10')&&$('#pairRange').innerText.includes('中断')&&
      $('#pairIndex').innerText==='1 / 8','sparse reverse selection keeps true pair count, interruption and original direction');
    await click('#pairSensitive');
    await check(()=>$('#pairIndex').innerText==='8 / 8'&&$('#pairLess').innerText==='+1.0000'&&
      $('#pairY').innerText==='0 %'&&$('#pairReason').innerText.includes('最大')&&pin===90&&anchor===99,
      'sensitivity selects the influential reading, recomputes r and leaves both references intact');
    const rows=await csv('#pairExport');
    ok(rows.length===9&&rows[0].includes('CPU (%)')&&rows[0].includes('GPU (%)')&&
      rows[2].split(',')[0]===await p.evaluate(()=>new Date(series.time[92]).toISOString())&&rows.at(-1).split(',')[3]==='0',
      'paired CSV contains only the complete pairs in timestamp order, including a real zero');
    await p.locator('#pairStep').focus();await key('Home');await key('ArrowRight');
    await check(()=>$('#pairClock').textContent.startsWith(clock(series.time[92]))&&$('#pairIndex').innerText==='2 / 8'&&
      $('#pairAnnounce').textContent.includes('去掉此点后 r'),'slider uses the next actual paired reading and announces the coefficient');
    await p.locator('#pairPrev').focus();await key('Enter');
    await check(()=>document.activeElement===$('#pairStep')&&$('#pairPrev').disabled&&$('#pairJump').disabled,
      'reaching a keyboard endpoint moves focus back to the slider');
    await key('Escape');
    await check(()=>pin===90&&anchor===99&&document.activeElement.matches('.pair-open')&&!$('#pairInspector').open,
      'closing the inspector restores focus and the initial interval');
    await click('.pair-open');await click('#pairNext');await click('#pairJump');
    await check(()=>pin===92&&anchor===99&&document.activeElement===$('#chart')&&series.gpu[91]===null&&series.gpu[99]===0,
      'only the jump action changes B, never compressing a missing sample into a false timestamp');
    await choose('constant');await click('.pair-open');await click('#pairUndefined');
    await check(()=>$('#pairAll').innerText==='+1.0000'&&$('#pairLess').innerText==='—'&&
      $('#pairReason').innerText.includes('常量')&&$('#pairIndex').innerText==='6 / 6',
      'the point whose omission makes r undefined is identified separately from numeric changes');
    await key('Escape');await choose('one');await click('.pair-open');
    await check(()=>$('#pairStep').disabled&&$('#pairSensitive').disabled&&$('#pairAll').innerText==='—'&&
      $('#pairReason').innerText.includes('不足')&&$('#pairY').innerText==='0 %','one pair can be located without claiming a correlation');
    await key('Escape');await choose('empty');
    ok(await p.locator('.pair-open').isDisabled(),'an empty intersection has no scatter action');
    await choose('micro');await click('.pair-open');
    for(const w of [320,385,760,820,1410]){
      await resize(w,w<600?635:895);
      await p.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
      await check(()=>{
        const d=$('#pairInspector'),r=d.getBoundingClientRect(),t=$$('#pairPlot text').map(e=>e.getBoundingClientRect());
        return d.scrollWidth<=d.clientWidth+1&&t.length>2&&t.every(a=>a.left>=r.left&&a.right<=r.right)&&
          t.every((a,i)=>t.slice(i+1).every(b=>a.right<=b.left||b.right<=a.left||a.bottom<=b.top||b.bottom<=a.top));
      },'near-equal tick labels stay legible and within the dialog at '+w);
    }
    await key('Escape');await p.setViewportSize(original);
    await p.evaluate(()=>{pause(false);anchor=58;selectPoint(220)});
    await click('.corr-item[data-cell="11"]');await click('.pair-open');
    await p.waitForSelector('#pairPin');
    await cleanShot('studio-pairs');
    const dot=p.locator('#pairPlot circle:not(#pairPin)').nth(25);
    const rect=await dot.boundingBox();
    await p.mouse.click(rect.x+rect.width/2,rect.y+rect.height/2);
    await check(()=>$('#pairIndex').innerText.startsWith('26 / ')&&anchor===58&&pin===220,'clicking a scatter point inspects a sample without moving A or B');
    await key('Escape');
  }finally{
    await p.setViewportSize(original);
    await p.evaluate(()=>{if($('#pairInspector').open)$('#pairInspector').close();pause(false);changeGroup(0)});
  }
};
