'use strict';
// Open ordinary same-origin windows from the synthetic page. Sharing an
// origin/session must not let visibility, reconnection or teardown of one
// browser document pause another document's telemetry.
module.exports=async function windows({p,other,ok}){
  const opened=[],errors=[];
  const open=async blocked=>{
    const [tab]=await Promise.all([p.waitForEvent('popup'),p.evaluate(()=>!!window.open('/','_blank'))]);
    opened.push(tab);
    tab.on('pageerror',()=>errors.push('page error'));
    await tab.locator('main[data-ready="true"]').waitFor();
    if(blocked)await tab.waitForFunction(()=>model?.testing&&!connected&&!$('#error').hidden&&$('#error').textContent.includes('4 个页面'));
    else await tab.waitForFunction(()=>model?.testing&&connected&&model.tick>=1501);
    return tab;
  };
  const state=tab=>tab.evaluate(()=>({
    tick:model.tick,seq:streamSequence,ready:connected&&$('#error').hidden,rows:model.series.time.length,
    ordered:model.series.time.every((t,i,a)=>!i||a[i-1]<t)
  }));
  const advance=async(tab,n)=>{
    const from=(await state(tab)).tick;
    await tab.waitForFunction(t=>model.tick>=t,from+n,{timeout:(n+6)*1000});
  };
  try{
    const third=await open(false),fourth=await open(false);
    const views=[p,other,third,fourth];
    const initial=await Promise.all(views.map(state));
    const extra=await open(true);
    await other.evaluate(()=>api('hide'));
    const idle=(await state(other)).tick;
    await advance(p,3);
    const later=await Promise.all(views.map(state));
    ok(later.every((s,i)=>s.ready&&s.seq===initial[i].seq&&s.ordered&&s.rows===300&&
      (i===1?s.tick<=idle+1:s.tick>=initial[i].tick+2)),
      'four compressed streams coexist and hiding one page leaves the other three streaming');
    await other.evaluate(async()=>{
      const earlier=pageSequence;
      await api('wake');
      await api('hide '+pageId+' '+earlier);
    });
    await other.waitForFunction(t=>model.tick>=t,later[0].tick);
    await advance(other,1);
    ok((await state(other)).ordered,'waking a page reconciles missed rows and a late hide cannot stall the stream');
    await fourth.close();
    await extra.click('#retry');
    await extra.waitForFunction(()=>connected&&$('#error').hidden);
    await advance(extra,1);
    ok((await state(extra)).ordered&&(await state(p)).seq===initial[0].seq,
      'an extra window reports the limit and can reconnect after a slot is released');
    await third.selectOption('#scale','slow');
    await third.waitForFunction(()=>range==='slow'&&!switching&&connected);
    await third.reload();await third.waitForFunction(()=>model?.testing&&connected);
    await extra.close();await third.close();
    await advance(p,4);
    const end=await state(p),second=await state(other);
    ok(end.ready&&second.ready&&end.seq===initial[0].seq&&second.seq===initial[1].seq&&
      end.ordered&&second.ordered&&end.rows===300&&second.rows===300&&!errors.length,
      'scale changes, reloads and the detach grace period do not retire active peers');
  }finally{
    for(const tab of opened)if(!tab.isClosed())await tab.close();
  }
};
