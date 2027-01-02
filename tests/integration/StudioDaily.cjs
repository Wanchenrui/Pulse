'use strict';
// Synthetic Studio only. Keep the fixture's applied settings intact. The
// enclosing experience test also checks that no control command was sent.
module.exports=async function daily({p,check,ok,click,key,cleanShot,resize,clickTab}){
  const viewport=p.viewportSize();
  await resize(320,720);
  await clickTab(2);
  await check(()=>{
    const plane=model.aether,sample=model.sample,applied=saved.brain,draft=config.brain,online=connected;
    try{
      model.aether={...plane,authority:'Observer',paused:false,pendingCount:0,thermalStage:1};
      model.sample={...sample,locked:false,cpuTemp:80,cpuStamp:1,packageVerified:true};
      saved.brain={...applied,dryRun:false,thermal:true};
      config.brain={...saved.brain,dryRun:true};
      showTemperatureSource();
      const observed=$('#policyMode').textContent.includes('当前仅观察')&&
        $('#policyMode').textContent.includes('设置 · 允许调整')&&
        $('#policyMode .policy-draft')?.textContent.includes('只记录建议')&&
        $('#guardMode').textContent.includes('观察')&&$('#policyImpact').textContent.includes('高温保护');
      model.aether={...model.aether,authority:'Active',paused:true};
      showTemperatureSource();
      const paused=$('#guardMode').textContent.includes('暂停')&&!!$('#stages .current');
      connected=false;showTemperatureSource();
      return observed&&paused&&$('#guardMode').textContent.includes('连接中断')&&
        $('#tempSource').textContent.includes('上次采样')&&!$('#stages .current');
    }finally{
      model.aether=plane;model.sample=sample;saved.brain=applied;config.brain=draft;
      connected=online;showTemperatureSource();
    }
  },'saved permission, a draft, observation, pause and a disconnected temperature have separate meanings');
  await check(()=>{
    const applied=saved.brain,draft=config.brain,plane=model.aether,sample=model.sample;
    const conflict=$('#conflict'),clear=conflict.hidden,closed=$('#policyCompare').hidden;
    try{
      model.aether={...plane,authority:'Active',paused:false,pendingCount:0};
      model.sample={...sample,locked:false,packageVerified:false};
      saved.brain={...applied,dryRun:false,thermal:false,jobGovernor:false,allowJobAssignment:false,
        rules:[{...freshRule('cpuTemp'),action:'cool',dryRun:false}]};
      config.brain=structuredClone(saved.brain);
      Object.assign(config.brain,{thermal:true,jobGovernor:true,allowJobAssignment:true,learning:true});
      rules();
      if(closed)$('#comparePolicy').click();
      const notes=$('#policyImpact').textContent;
      const consequences=notes.includes('1 条规则')&&notes.includes('尚未核验')&&notes.includes('作业组');
      conflict.hidden=false;showTemperatureSource();
      const label=()=>$('#policyCompare thead th:nth-child(2)').textContent;
      const stale=label()==='原设置'&&$('#policyMode').textContent.includes('原设置');
      conflict.hidden=true;saved.brain.dryRun=true;showTemperatureSource();
      const pending=label()==='已应用'&&$('#guardMode').textContent.includes('待核验');
      model.aether.pendingCount=1;showTemperatureSource();
      return consequences&&stale&&pending&&$('#guardMode').textContent.includes('恢复');
    }finally{
      if(closed&&!$('#policyCompare').hidden)$('#comparePolicy').click();
      saved.brain=applied;config.brain=draft;model.aether=plane;model.sample=sample;conflict.hidden=clear;rules();
    }
  },'the draft explains newly actionable cooling and job assignment, and an open comparison tracks stale settings and recovery');
  await check(()=>{
    const applied=saved.brain,draft=config.brain;
    try{
      saved.brain={...applied,dryRun:true,rules:[freshRule('cpu')]};
      config.brain=structuredClone(saved.brain);
      config.brain.dryRun=false;
      config.brain.rules[0].dryRun=false;
      rules();
      const changes=draftChanges();
      return changes.some(([path,a,b])=>path.endsWith('执行方式')&&a==='只记录建议'&&b==='允许调整')&&
        changes.some(([path,a,b])=>path.includes('规则')&&path.endsWith('仅模拟')&&a==='开'&&b==='关')&&
        $('#policyImpact').textContent.includes('1 条规则')&&$('.rule-note').textContent.includes('草稿');
    }finally{saved.brain=applied;config.brain=draft;rules()}
  },'draft review names the global execution mode separately from simulation on a single rule');
  await check(()=>{
    const draft=config.brain;
    try{
      config.brain={...draft,rules:[{...freshRule('cpu'),id:'前台-A_Σ３ᾈ'},{...freshRule('cpu'),id:'有效名称'}]};
      rules();
      const [first,second]=$$('#flows [data-path$=".id"]'),notes=$$('#flows .rule-note');
      const valid=()=>[first,second].every(e=>e.getAttribute('aria-invalid')==='false');
      const edit=(value,isComposing=false)=>{
        second.value=value;
        second.setSelectionRange(1,1);
        second.dispatchEvent(new InputEvent('input',{bubbles:true,isComposing}));
      };
      second.focus({preventScroll:true});
      const before=notes[1].textContent;
      second.dispatchEvent(new CompositionEvent('compositionstart',{bubbles:true}));
      edit('待 确认',true);
      const composing=valid()&&notes[1].textContent===before&&config.brain.rules[1].id==='有效名称';
      second.dispatchEvent(new CompositionEvent('compositionend',{bubbles:true}));
      const invalid=second.getAttribute('aria-invalid')==='true'&&notes[1].textContent.includes('连字符');
      edit('前台-a_ς３ᾀ');
      const duplicate=notes.every(n=>n.textContent.includes('重复'))&&[first,second].every(e=>e.getAttribute('aria-invalid')==='true');
      edit('白名单_Ä１２');
      return composing&&invalid&&duplicate&&valid()&&ruleNameKey('ß')!==ruleNameKey('SS')&&
        notes.every(n=>!n.textContent.includes('重复'))&&
        document.activeElement===second&&second.selectionStart===1&&second.selectionEnd===1;
    }finally{config.brain=draft;rules();mark()}
  },'Unicode rule names validate after IME commit, clear both sides of a duplicate and keep the caret in place');
  const count=await p.evaluate(()=>config.brain.rules.length);
  await click('#newRule');
  await check(()=>{
    const name=$$('#flows [data-path$=".id"]').at(-1),r=name.getBoundingClientRect();
    return document.activeElement===name&&name.selectionEnd===name.value.length&&config.brain.rules.at(-1).dryRun&&
      r.top>=$('header').getBoundingClientRect().bottom&&r.bottom<innerHeight;
  },'adding a rule focuses its editable name on a narrow display and defaults to simulation');
  await p.fill('[data-path="brain.rules.'+count+'.id"]','日常检查');
  await click('[data-delete="'+count+'"]');
  await check(()=>document.activeElement===$('#restoreRule')&&document.documentElement.scrollWidth<=320,
    'removal offers an inline keyboard undo, without widening the page');
  await key('Enter');
  ok(await p.evaluate(n=>config.brain.rules.length===n+1&&config.brain.rules[n].id==='日常检查'&&
    document.activeElement===$('[data-path="brain.rules.'+n+'.id"]')&&!$('#restoreRule'),count),
    'undo restores the exact draft rule and its focus');
  await click('[data-dry="false"]');
  await check(()=>$('#policyMode .policy-draft')?.textContent.includes('允许调整')&&
    $('#policyMode').textContent.includes('只记录建议')&&document.documentElement.scrollWidth<=320,
    'a prepared change at 320 px leaves the applied setting visible');
  await cleanShot('studio-policy-draft');
  await click('#discard');await click('#confirm [value="yes"]');
  await p.waitForFunction(()=>!dirty&&!$('#policyMode .policy-draft'));
  await clickTab(3);
  await p.waitForFunction(()=>!auditPending&&history.length>=2);
  await resize(360,280);await click('#jumpLog');
  await check(()=>{
    const r=$('#search').getBoundingClientRect();
    return document.activeElement===$('#search')&&r.top>=$('header').getBoundingClientRect().bottom&&r.bottom<innerHeight;
  },'the audit shortcut keeps the search field on screen in a short landscape window');
  await resize(320,720);
  await p.fill('#search','音频');
  await check(()=>{
    const search=$('#search');
    search.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',isComposing:true,bubbles:true}));
    return document.activeElement===search;
  },'input method confirmation stays in the audit search');
  await key('Enter');
  await check(()=>document.activeElement===$('#log details:not([hidden]) summary')&&
    document.activeElement.parentElement.open,'Enter opens and focuses the first matching decision');
  await click('#log details:not([hidden]) [data-same-target]');
  await check(()=>document.activeElement===$('#auditTarget')&&$('#auditTarget').textContent.includes('sample-worker.exe')&&
    !$('#includeEvidence').checked&&document.documentElement.scrollWidth<=320,
    'program filtering visibly focuses the new condition and never opts in to sensitive copying');
  await click('#auditTarget');
  await check(()=>$('#search').value==='音频'&&document.activeElement===$('#search')&&$('#auditTarget').hidden,
    'removing the exact program condition retains keywords and returns to search');
  await click('#clearFilter');
  await check(()=>{
    const original=history,first=original[0],second=structuredClone(first);
    second.replay={version:1,points:[[500,0,0,0,0,600,0,0,0,0,0]]};
    const pick=$('#reviewPick');
    try{
      updateLog([first,second],false);
      feedbackReview.expectNew();
      pick.selectedIndex=1;pick.dispatchEvent(new Event('input',{bubbles:true}));pick.dispatchEvent(new Event('change'));
      const lanes=$$('#reviewPlot .review-lane');
      const distinct=pick.selectedIndex===1&&pick.options[0].text!==pick.options[1].text&&
        $('#reviewSample').disabled&&lanes.length===4&&lanes.every((el,i)=>!!el.querySelector('[data-idx]')===(i>=2));
      const newer={...first,time:new Date(Date.parse(first.time)+1000).toISOString()};
      updateLog([newer,first,structuredClone(second)],false);
      const preserved=pick.selectedIndex===2&&$('#reviewSample').disabled&&!$('#latestReview').hidden;
      pick.focus({preventScroll:true});updateLog([original[1]],false);
      return distinct&&preserved&&$('#review').hidden&&document.activeElement===$('#search');
    }finally{updateLog(original,false)}
  },'same-time feedback stays distinguishable, zero P99 is missing, zero load is real, and explicit review beats auto-selection');
  await check(()=>{
    const original=history,base=original[1],name='render worker.exe',times=model.series.time;
    const rows=Array.from({length:100},(_,i)=>({...base,time:new Date(times.at(-1-i)).toISOString(),
      target:i===0?name:i===1?name.toUpperCase():i===2?'other-'+name:'worker-'+i+'.exe',
      evidence:[name]}));
    const changes=new MutationObserver(()=>{});
    try{
      updateLog(rows,false);
      $('#auditPeriod').value='5';filterAudit();
      $('#log [data-same-target]').click();
      const exact=$$('#log details:not([hidden])').length===2&&$('#matchCount').textContent==='2 / 100';
      $('#auditTarget').click();
      const last=$$('#log details summary').at(-1);
      last.focus({preventScroll:true});
      for(const node of [$('#log'),$('#auditPills')])
        changes.observe(node,{attributes:true,childList:true,characterData:true,subtree:true});
      $$('#log details').forEach(locateButton);filterAudit();
      const unchanged=changes.takeRecords().length===0;
      updateLog(structuredClone(rows),false);
      const repeated=changes.takeRecords().length===0&&document.activeElement===last;
      updateLog(rows.slice(0,-1),false);
      return exact&&unchanged&&repeated&&document.activeElement===$$('#log details summary').at(-1);
    }finally{
      changes.disconnect();$('#clearFilter').click();updateLog(original,false);
    }
  },'100-record audit excludes suffix and evidence matches, skips unchanged DOM writes and retains focus on expiration');
  await check(()=>{
    const original=history,base=original[1],times=model.series.time;
    let rows=Array.from({length:100},(_,i)=>({...base,time:new Date(times.at(-1-i)).toISOString(),
      target:'log-'+i+'.exe',evidence:['capture '+i]}));
    try{
      updateLog(rows,false);
      const inspected=$$('#log details')[20],button=inspected.querySelector('[data-copy-audit]');
      inspected.open=true;button.focus({preventScroll:true});
      for(let n=1;n<=12;n++){
        // Different events may share the same timestamp. Preserve the node,
        // the item each action targets and the user's explicit disclosure.
        rows=[{...rows[0],target:'incoming-'+n+'.exe'},...rows.slice(0,-1)];
        updateLog(structuredClone(rows),false);
        const id=String(20+n),data=inspected.querySelector('[data-exempt]').dataset;
        if(document.activeElement!==button||!inspected.open||button.dataset.copyAudit!==id||
          data.exempt!==id||history[+id].target!=='log-20.exe'||$('#log').children.length!==100)return false;
      }
      inspected.querySelector('[data-same-target]').click();
      const selected=$$('#log details:not([hidden])');
      return selected.length===1&&selected[0]===inspected&&$('#auditTarget').textContent.includes('log-20.exe');
    }finally{$('#clearFilter').click();updateLog(original,false)}
  },'twelve rolling replacements keep the active summary, disclosure and per-program actions bound to the same record');
  await check(()=>{
    const original=history,base=history[1],scene={...base,rule:'SCENE'};
    try{
      updateLog([{...base,rule:'MEM_TEST'},scene],false);
      $('[data-audit-pill="mem"]').focus({preventScroll:true});
      updateLog([scene],false);
      const active=document.activeElement===$('[data-audit-pill="all"]');
      updateLog([],false);
      return active&&document.activeElement===$('#search');
    }finally{updateLog(original,false)}
  },'expiring categories move focus to the active filter or the search field');
  await clickTab(0);
  await p.setViewportSize(viewport);
};
