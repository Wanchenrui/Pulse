'use strict';
// Synthetic fixture only. Repeat a frame in one JS task so SSE or a cursor
// update cannot be mistaken for work performed by the second draw itself.
module.exports=async function stability({p,check}){
  await check(()=>{
    const observer=new MutationObserver(()=>{});
    draw();
    const row=$('#detail > *'),action=$('#inspectMoment');
    observer.observe($('#live'),{subtree:true,childList:true,attributes:true,characterData:true});
    try{
      draw();
      return row&&row===$('#detail > *')&&action===$('#inspectMoment')&&observer.takeRecords().length===0;
    }finally{observer.disconnect()}
  },'a repeated daily reading keeps controls mounted and does not mutate any live DOM nodes');

  await check(()=>{
    const old=model.sample,focus=document.activeElement;
    const observer=new MutationObserver(()=>{});
    const feed=(warning,detail,severity=3)=>{
      model.sample={...old,warning,detail,severity,brainAlert:0};liveHeading();
      return observer.takeRecords().length;
    };
    try{
      feed('','',0);
      observer.observe($('#alarmStatus'),{subtree:true,childList:true,characterData:true});
      if(!feed('内存告急','提交量 97%'))return false;
      const action=$('#alarm [data-alert]');
      action.focus({preventScroll:true});
      if(feed('内存告急','提交量 98%')||feed('内存告急','提交量 99%'))return false;
      if(document.activeElement!==action||!$('#alarm').innerText.includes('99%')||
         $('#alarmStatus').textContent!=='内存告急。提交量 97%')return false;
      if(!feed('显卡温度较高','85°C',1)||feed('显卡温度较高','86°C',1))return false;
      if(!feed('显卡温度较高','87°C',2)||!feed('','',0)||$('#alarmStatus').textContent)return false;
      const brain=(n)=>{
        model.sample={...old,severity:0,brainAlert:1,brainStatus:'CPU 让路 '+n,brainDetail:'进程数量 '+n};liveHeading();
        return observer.takeRecords().length;
      };
      return brain(2)>0&&brain(3)===0&&$('#alarm').textContent.includes('CPU 让路 3');
    }finally{
      observer.disconnect();model.sample=old;liveHeading();focus?.focus({preventScroll:true});
    }
  },'alert actions keep focus and only new conditions or severity changes update the announcement');

  // Exercise a real View Transition if available, as well as the direct path.
  // No view preference is persisted by paperMode().
  await p.emulateMedia({colorScheme:'light',forcedColors:'none',reducedMotion:'no-preference'});
  await check(async()=>{
    const root=document.documentElement,setting=root.dataset.reduced;
    const finish=async el=>Promise.allSettled(el.getAnimations().map(a=>a.finished));
    try{
      root.dataset.reduced='false';
      go(2,false);
      const target=$('#rules'),enter=target.getAnimations();
      await finish(target);go(0,false);await finish($('#live'));
      const y=$('#chart').getBoundingClientRect().top;
      root.dataset.reduced='true';
      getComputedStyle($('#live')).opacity;
      root.dataset.reduced='false';
      const still=!$('#live').getAnimations().length&&$('#chart').getBoundingClientRect().top===y;
      return still&&enter.some(a=>a.transitionProperty==='opacity')&&enter.some(a=>a.transitionProperty==='transform');
    }finally{
      if(setting===undefined)delete root.dataset.reduced;else root.dataset.reduced=setting;
      if(tab!==0)go(0,false);
    }
  },'opening a page animates it once and re-enabling motion never shifts the visible chart');
  await check(async()=>{
    const root=document.documentElement,original=root.dataset.night==='true',setting=root.dataset.reduced;
    const matches=night=>root.dataset.night===String(night)&&geometry.colors.join()===chartColors().join()&&
      $('#paper').getAttribute('aria-pressed')===String(night);
    const clean=()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));
    try{
      root.dataset.reduced='false';
      const previous=chartColors().join();
      paperMode(!original,true);
      const first=appearanceTransition;
      if(document.startViewTransition&&!first)return false;
      await first?.updateCallbackDone;
      if(!matches(!original)||previous===geometry.colors.join())return false;
      paperMode(original,true);paperMode(!original,true);paperMode(original,true);
      await appearanceTransition?.finished;await clean();
      if(!matches(original)||root.hasAttribute('data-swapping'))return false;
      root.dataset.reduced='true';
      paperMode(!original,true);
      return !appearanceTransition&&matches(!original);
    }finally{
      if(setting===undefined)delete root.dataset.reduced;else root.dataset.reduced=setting;
      paperMode(original);await clean();
    }
  },'the rendered canvas and page share a palette during changes, rapid toggles and reduced motion');
  for(const media of [{reducedMotion:'reduce',forcedColors:'none'},{reducedMotion:'no-preference',forcedColors:'active'}]){
    await p.emulateMedia(media);
    await check(()=>{
      const before=document.documentElement.dataset.night==='true';
      try{
        paperMode(!before,true);
        return !appearanceTransition&&document.documentElement.dataset.night===String(!before);
      }finally{paperMode(before)}
    },'no animated snapshot for '+(media.forcedColors==='active'?'forced colors':'system reduced motion'));
  }
  await p.emulateMedia({forcedColors:'none',reducedMotion:null,colorScheme:'light'});
};
