'use strict';
// Exercise the editor in the synthetic fixture only. Never apply a draft.
module.exports=async function workshop({p,check,ok,click,key,cleanShot,resize,clickTab}){
  const viewport=p.viewportSize();
  const start=await p.evaluate(()=>({tab,page,selected,active:model.page,pinned:saved.horizon.pinned}));
  await resize(390,900);
  await clickTab(1);
  await click('[data-profile="'+start.active+'"]');
  await p.waitForSelector('#preview [data-slot]');
  await check(()=>{
    const original=saved,draft=config;
    try{
      saved={...saved,auto:false,page};
      config=structuredClone(saved);
      workshop();
      const current=()=>$('#useProfile:disabled')?.textContent.includes('正在使用')&&!$('#previewState').hasAttribute('data-draft');
      const pending=()=>$('#useProfile:disabled')?.textContent.includes('待应用')&&$('#previewState').textContent.includes('未应用');
      if(!current())return false;
      const name=$('#layout [data-path$=".name"]');
      name.value='预览名称';name.dispatchEvent(new Event('input',{bubbles:true}));
      if(!pending()||!$('#compareLayout').disabled||$('#layoutStatus').textContent.includes(name.value))return false;
      name.value=saved.profiles[page].name;name.dispatchEvent(new Event('input',{bubbles:true}));
      if(!current())return false;
      $('#pillSwap').click();
      const pair=pending()&&!$('#compareLayout').disabled;
      $('#pillSwap').click();
      return pair&&current()&&!dirty;
    }finally{saved=original;config=draft;refreshForms()}
  },'an active layout separates unapplied names and compact pairs from its saved title and restores the current indicator on undo');
  await click('#pillSwap');
  await click('[data-profile="'+((start.active+1)%3)+'"]');
  await check(()=>dirty&&!$('#previewState').hasAttribute('data-draft')&&$('#compareLayout').disabled,
    'a draft on one layout does not mark another preview as changed');
  await click('[data-profile="'+start.active+'"]');
  await click('#compareLayout');
  await p.waitForFunction(()=>$('#savedPreview .preview-scroll').tabIndex===0&&$('#savedBar').hasAttribute('aria-label'));
  await p.locator('#preview [data-slot="0"]').press('Home');
  await p.waitForFunction(()=>$('#preview').hasAttribute('data-right')&&!$('#preview').hasAttribute('data-left'));
  await check(()=>$('#previewState').textContent.includes('未应用')&&$('#previewState').getAttribute('role')==='status'&&
    $$('.pan-guide').every(e=>e.clientWidth>0||e.getClientRects().length>0)&&document.documentElement.scrollWidth<=390,
    'both scrollable previews have a visible cue and the draft is distinct from the applied bar at 390 px');
  await cleanShot('studio-workshop-draft-390');
  await key('End');
  await p.waitForFunction(()=>$('#preview').hasAttribute('data-left')&&!$('#preview').hasAttribute('data-right'));
  await check(()=>selected===config.profiles[page].slots.length-1&&document.activeElement===$$('#preview [data-slot]').at(-1)&&
    !$('#savedPreview .preview-scroll').hasAttribute('data-left'),
    'End reveals the last reading without scrolling the saved comparison');
  await key('Home');
  await p.focus('#savedPreview .preview-scroll');
  await key('ArrowRight');
  await p.waitForFunction(()=>$('#savedPreview .preview-scroll').hasAttribute('data-left'));
  await resize(1440,950);
  await p.waitForFunction(()=>$('#savedPreview .preview-scroll').tabIndex===-1);
  await check(()=>!$('#preview[data-right],#preview[data-left]')&&$$('.pan-guide').every(e=>!e.getClientRects().length),
    'the applied comparison supports keyboard scrolling and drops its extra tab stop and cues when both bars fit');
  await click('#pillSwap');
  await resize(320,720);
  if(!start.pinned)await click('#layout [data-path="horizon.pinned"]');
  await check(()=>$('#pillTogglePin').textContent==='取消固定展开'&&$('#layout').textContent.includes('顶部「定格」')&&
    document.documentElement.scrollWidth<=320,'the compact editor names the fixed expansion control and explains returning to live readings');
  await click('#pillTogglePin');
  if(start.pinned)await click('#pillTogglePin');
  ok(await p.evaluate(()=>!dirty&&$('#compareLayout').disabled&&!$('#previewState').hasAttribute('data-draft')),
    'undoing a pin change restores the previous state without saving or selecting a different layout');
  await click('[data-profile="'+start.page+'"]');
  await p.evaluate(index=>selectSlot(index),start.selected);
  await resize(viewport.width,viewport.height);
  await clickTab(start.tab);
};
