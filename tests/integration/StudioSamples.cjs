'use strict';
// Synthetic fixture only. Distinguish a snapshot from an advancing live ring
// and the visible window from an A–B selection that extends beyond the zoom.
module.exports=async function samples({p,check,ok,click,key,cleanShot,resize}){
  const viewport=p.viewportSize();
  const waitPaint=()=>p.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
  const inspect=()=>click('#showSamples');
  const filter=value=>p.selectOption('#sampleFilter',value);
  const rowIds=()=>p.evaluate(()=>$$('#sampleTable [data-sample]').map(b=>+b.dataset.sample).join());
  const wholeColumn=async(i,message)=>{
    await waitPaint();
    ok(await p.evaluate(index=>{
      const scroll=$('#sampleScroll'),head=$('#sampleTable').tHead.rows[0].cells,box=scroll.getBoundingClientRect();
      const time=head[0].getBoundingClientRect(),metric=head[index+1].getBoundingClientRect();
      return !$('#sampleColumns').hidden&&$('#sampleColumnsShown').textContent===(index+1)+' / 8 列'&&
        Math.abs(time.left-box.left-scroll.clientLeft)<1.5&&Math.abs(metric.left-time.right)<1.5&&
        Math.abs(metric.right-box.left-scroll.clientLeft-scroll.clientWidth)<1.5&&pin===100&&anchor===150;
    },i),message);
  };
  await p.waitForFunction(()=>series?.time.length===300);
  await check(()=>model.testing&&range==='fast'&&!paused&&tab===0&&group===0&&series.time.length===300,
    'sample table starts on the synthetic live chart');
  try{
    await inspect();
    const opened=await p.evaluate(()=>({tick:model.tick,rows:$('#sampleTable').innerText}));
    await p.waitForFunction(tick=>model.tick>tick,opened.tick);
    ok(await p.evaluate(rows=>$('#sampleInspector').open&&!paused&&$('#sampleTable').innerText===rows&&
      $('#sampleScope').hidden&&$('#sampleSource').innerText.includes('快照')&&
      $$('#sampleTable tbody tr').length===20&&$('#sampleTable [data-sample]').dataset.sample==='299',opened.rows),
      'an advancing live ring leaves the displayed snapshot, paging and focus alone');
    await cleanShot('studio-samples');
    await key('Escape');
    await p.waitForFunction(()=>!$('#sampleTable tbody tr'));
    await check(()=>!paused&&document.activeElement===$('#showSamples')&&!$('#sampleInspector').open,
      'dismissing the table releases its rows, stays live and restores trigger focus');
    await check(()=>{
      const old=model.series,sample=model.sample;
      try{
        series=model.series=structuredClone(old);
        series.time[298]=series.time[299];
        series.disk1Read[298]=33;series.disk1Read[299]=11;
        model.sample={...sample,disk1Label:'<b>盘甲</b>',diskCount:2};
        changeGroup(4);openSamples();
        const text=$('#sampleTable thead').textContent;
        model.sample={...sample,disk1Label:'新盘',diskCount:1};series.disk1Read.fill(null);
        $('#sampleTable [data-sample="299"]').click();
        return text.includes('<b>盘甲</b>')&&!$('#sampleTable thead b')&&paused&&pin===299&&series!==model.series&&
          series.disk1Read[pin]===11&&label('disk1Read').startsWith('<b>盘甲</b>')&&document.activeElement===$('#chart');
      }finally{model.sample=sample;model.series=old;pause(false);changeGroup(0)}
    },'a jump freezes the original values and escaped drive identity even for repeated timestamps and hotplug');

    await p.evaluate(()=>{
      selectPoint(90);
      series.cpu.splice(90,10,4,0,3,null,99,2.000004,1,5,2,2.000004);
      series.signals[89]=1<<11;series.signals.fill(0,90,96);series.signals[94]=1<<21;series.signals.fill(8|(1<<11),96,100);
      anchor=99;measureBounds=[92,96];muted.add('memory');draw();
    });
    await inspect();
    await check(()=>$('#sampleScope').value==='selection'&&$$('#sampleTable tbody tr').length===10&&
      $('#sampleTable tr[data-marker="A"] button').dataset.sample==='99'&&
      $('#sampleTable tr[data-marker="B"] button').dataset.sample==='90'&&
      !$('#sampleTable thead').innerText.includes(label('memory'))&&$('#sampleTable [data-sort="0"]').innerText.includes('%')&&
      $('#sampleTable [data-sample="95"]').closest('tr').cells[1].innerText==='2.000004',
      'a reverse selection includes both endpoints, exact readings, units and only unmuted curves');
    await filter('missing');
    ok(await rowIds()==='93'&&await p.getByRole('cell',{name:'缺测'}).count()===1,'a missing cell is named and a real zero is kept distinct');
    await filter('gap');ok(await rowIds()==='94','interruption filtering keeps the original sample');
    await filter('change');ok(await rowIds()==='95,96','state changes compare consecutive unsorted samples inside the chosen interval');
    await check(()=>$('#sampleTable tbody').textContent.includes('不再标记 采样中断')&&
      $('#sampleTable tbody').textContent.includes('新增标记 CPU 让路、音频事件可用'),
      'state changes name the added and removed flags, including signals omitted from the concise chart labels');
    await filter('all');
    await click('#sampleTable [data-sort="0"]');
    ok(await rowIds()==='91,96,98,95,99,92,90,97,94,93','ascending values preserve zeros and ties and put gaps last');
    await click('#sampleTable [data-sort="0"]');
    ok(await rowIds()==='94,97,90,92,95,99,98,96,91,93','descending values still put missing cells last');
    await p.selectOption('#sampleScope','window');
    await check(()=>$('#sampleTable th[aria-sort="descending"] [data-sort="0"]')!==null&&
      $$('#sampleTable tbody tr').length===5&&pin===90&&anchor===99&&frameLimits().join()==='92,96',
      'the zoomed window and the selected interval can be inspected independently without moving either point');
    await p.selectOption('#sampleScope','selection');
    await click('#sampleTable [data-sample="97"]');
    await check(()=>pin===97&&anchor===99&&!measureBounds&&document.activeElement===$('#chart'),
      'only an explicit jump moves B, revealing the true out-of-view point');

    await p.evaluate(()=>{pause(false);changeGroup(6);anchor=150;selectPoint(100)});
    await inspect();await resize(320,568);await waitPaint();
    await check(()=>{
      const d=$('#sampleInspector'),scroll=$('#sampleScroll');
      return d.scrollWidth<=d.clientWidth+1&&scroll.scrollWidth>scroll.clientWidth&&
        $$('#sampleTable thead th[scope="col"]').length===9&&$$('#sampleTable tbody th[scope="row"]').length===20;
    },'at 320px the seven-channel table keeps native column and row headers inside a local scroll region');
    await cleanShot('studio-samples-320');
    await wholeColumn(0,'a narrow table exposes its column count and a full first metric beside the time');
    await click('#sampleNextCol');await wholeColumn(1,'the column button advances without sorting or moving a sample');
    await p.locator('#sampleScroll').focus();await key('ArrowRight');
    await wholeColumn(2,'right arrow in the table pans by exactly one column');
    await p.locator('#sampleTable [data-sort="2"]').focus();await key('ArrowRight');await key('Enter');
    await wholeColumn(3,'heading navigation followed by a sort retains the requested column');
    await check(()=>document.activeElement.dataset.sort==='3'&&document.activeElement.closest('th').getAttribute('aria-sort')==='ascending',
      'sorting retains focus on the selected heading');
    await click('#sampleForward');
    await p.locator('#sampleTable tbody button[tabindex="0"]').focus();await key('PageDown');
    await wholeColumn(3,'cross-page row navigation and focus on the sticky time do not pan backward');
    for(let i=0;i<4;i++)await key('ArrowRight');
    await wholeColumn(7,'the final status column aligns with the pinned time without exposing part of the previous column');
    await check(()=>document.activeElement.dataset.position==='40'&&$('#sampleNextCol').getAttribute('aria-disabled')==='true',
      'horizontal navigation preserves the current row and exposes the right boundary');
    await filter('gap');await waitPaint();
    await check(()=>!$('#sampleEmpty').hidden&&$('#sampleEmpty').getBoundingClientRect().left>=$('#sampleScroll').getBoundingClientRect().left,
      'empty filter feedback remains in view after scrolling to the last column');
    await filter('all');await wholeColumn(7,'clearing the filter preserves the viewed status column');
    await p.locator('#sampleTable tbody button[tabindex="0"]').focus();await key('End');
    await p.evaluate(()=>{
      const nodes=[$('#sampleInspector'),...$$('#sampleInspector *')];
      const sizes=nodes.map(e=>parseFloat(getComputedStyle(e).fontSize));
      nodes.forEach((e,i)=>{e.style.fontSize=sizes[i]*1.5+'px'});
    });
    await wholeColumn(7,'150% text preserves the last column and the fixed time');
    await check(()=>{
      const button=document.activeElement,box=button.getBoundingClientRect(),scroll=$('#sampleScroll');
      return button.dataset.position==='50'&&box.top>=$('#sampleTable thead th').getBoundingClientRect().bottom-1&&
        box.bottom<=scroll.getBoundingClientRect().top+scroll.clientHeight+1&&button.scrollWidth<=button.clientWidth+1;
    },'enlarging text keeps the keyboard-selected time visible below the sticky headings');
    await p.evaluate(()=>[$('#sampleInspector'),...$$('#sampleInspector *')].forEach(e=>e.style.removeProperty('font-size')));
    await key('Escape');await waitPaint();
    await resize(353,216);await p.evaluate(()=>openSamples());await waitPaint();
    await check(()=>{
      const scroll=$('#sampleScroll'),box=scroll.getBoundingClientRect(),dialog=$('#sampleInspector').getBoundingClientRect();
      return scroll.clientHeight-$('#sampleTable thead').offsetHeight>=85&&box.bottom<=dialog.bottom&&
        $('#sampleTable tbody tr').getBoundingClientRect().bottom<=box.bottom+1;
    },'at 353 by 216 the header and a complete sample are visible together before scrolling the dialog');
    await cleanShot('studio-samples-short');
    await p.locator('#sampleNextCol').focus();
    await resize(1440,900);await waitPaint();
    await p.waitForFunction(()=>$('#sampleColumns').hidden);
    await check(()=>document.activeElement===$('#sampleScroll')&&$('#sampleScroll').scrollWidth<=$('#sampleScroll').clientWidth+1,
      'widening the table removes unnecessary controls and returns their keyboard focus to the scroll region');
    await resize(320,568);await waitPaint();
    await p.locator('#sampleScroll').focus();
    for(let i=0;i<8;i++){
      await key('Tab');await waitPaint();
      const visible=await p.evaluate(index=>{
        const b=document.activeElement,cell=b.getBoundingClientRect(),left=$('#sampleTable thead th').getBoundingClientRect();
        const box=$('#sampleScroll');
        return +b.dataset.sort===index-1&&cell.left>=(index?left.right:left.left)-1&&
          cell.right<=box.getBoundingClientRect().left+box.clientWidth+1;
      },i);
      ok(visible,'keyboard reaches the entire sortable heading at column '+(i+1));
    }
    await key('Tab');await key('End');await key('PageUp');await key('ArrowUp');await waitPaint();
    await check(()=>document.activeElement.dataset.sample==='129'&&$('#samplePage').value==='1'&&pin===100&&anchor===150&&
      document.activeElement.getBoundingClientRect().top>=$('#sampleTable thead th').getBoundingClientRect().bottom-1,
      'row keys cross page boundaries without changing the chart or hiding focus under sticky headers');
    await key('Enter');
    await check(()=>document.activeElement===$('#chart')&&anchor===150&&pin===129,'Enter applies the focused sample to B');
    await check(()=>{
      const sample=model.sample,letters='ABCDEFGHIJKLMNOPQRSTUVWXY'.split('').join('/');
      try{
        pause(false);model.sample={...sample,disk1Label:'Z',disk2Label:letters,diskCount:2};
        changeGroup(4);selectPoint(132);anchor=137;
        window.customMetricIds=['disk2Read','disk1Read'];
        series.disk2Read.fill(null);model.sample=sample;draw();
        const full=letters+' 读取',short='盘 2 读取';
        const track=$('#tracks .track'),cell=$('#interval tbody td');
        const intact=label('disk2Read')===full&&track.querySelector('span').innerText===short&&track.title.includes(full)&&
          cell.innerText.startsWith(short)&&cell.title===full&&$('#detail').textContent.includes(letters)&&
          $('#caption').textContent.includes(letters)&&$('#interval .stat-name').textContent.includes(full)&&
          document.documentElement.scrollWidth<=innerWidth;
        openSamples();
        const header=$('#sampleTable [data-sort="0"]');
        return intact&&header.textContent.includes(short)&&header.title.includes(full)&&$('#sampleGuide').textContent.includes(letters)&&
          $('#sampleInspector').scrollWidth<=$('#sampleInspector').clientWidth+1&&$$('#sampleTable tbody .sr-only').length===6;
      }finally{$('#sampleInspector').close();model.sample=sample;changeGroup(0);pause(false)}
    },'a long volume map keeps disk 2 identifiable even when it is first and entirely missing, without changing baseline labels');
    await p.setViewportSize(viewport);

    await check(()=>{
      selectPoint(128);
      try{
        window.customMetricIds=['cpuPower','gpuPower','dpc','phiStutter'];
        series.cpuPowerSource[128]='<u>模拟来源</u>';
        series.dpc[128]=.00002;series.phiStutter[128]=0;series.signals.fill(null);
        const first=new Date(2026,11,31,23,59,10).getTime();
        series.time=series.time.map((_,i)=>first+i*1000);
        draw();openSamples();
        const cells=$('#sampleTable tr[data-marker]').cells;
        const values=cells[1].innerText.includes('<u>模拟来源</u>')&&!cells[1].querySelector('u')&&
          cells[1].innerText.includes(series.cpuPowerWindowMs[128]+' ms')&&cells[2].innerText.includes(clock(series.gpuPowerStamp[128]))&&
          cells[3].innerText==='0.00002'&&cells[4].innerText==='0'&&cells[0].innerText.includes('01/01')&&
          $('#sampleRange').textContent.includes('12/31')&&!$('#sampleTable .sample-signal');
        $('#sampleFilter').value='gap';$('#sampleFilter').dispatchEvent(new Event('change'));
        return values&&!$('#sampleEmpty').hidden&&!$('#sampleTable tbody tr')&&pin===128;
      }finally{$('#sampleInspector').close();changeGroup(0);pause(false)}
    },'sensor timestamps, escaped sources, tiny readings, year boundaries and an empty filter are distinct from missing signals');

    await p.evaluate(async()=>{pause(false);await replayEvent(0)});
    await inspect();
    await check(()=>{
      const row=$('#sampleTable tbody tr[data-marker]');
      return eventReplay()&&$('#sampleSource').textContent.includes('事件回放')&&
        row.querySelector('time').innerText.includes(clock(series.time[pin]-5000))&&
        row.cells[1].querySelector('small').textContent===rowClock('cpuTemp',pin)&&
        row.cells[2].querySelector('small').textContent===rowClock('gpuTemp',pin)&&rowClock('gpuTemp',pin)!==rowClock('cpuTemp',pin);
    },'an event row uses the bucket start and the actual last reading time of each metric');
    await key('Escape');
    await p.evaluate(async()=>{pause(false);await replayGame()});
    await inspect();
    await check(()=>archive.game&&$('#sampleSource').innerText.includes('游戏片段')&&
      +$('#sampleTable tr[data-marker] button').dataset.sample===activeSample(),
      'game replay opens on its selected frame sample');
    await key('Escape');
    await check(()=>{
      const original=range;
      try{
        pause(false);changeGroup(0);selectPoint(120);range='slow';
        series.signals[120]=8;
        openSamples();
        const row=$('#sampleTable tr[data-marker]');
        const correct=$('#sampleSource').textContent.includes('5 秒均值')&&$('#sampleTable thead').innerText.includes('时段起点')&&
          row.innerText.includes('末次')&&row.innerText.includes('时段内曾出现');
        selectPoint(119);row.querySelector('button').click();
        return correct&&pin===119&&$('#sampleInspector').open&&!$('#sampleError').hidden;
      }finally{$('#sampleInspector').close();range=original;pause(false)}
    },'slow rows distinguish final state from aggregated flags and reject stale navigation');

    // RuleReplay has its own native ring. Keep the monitor deliberately
    // different to detect accidental reuse of its visible range or values.
    await p.evaluate(()=>{selectPoint(117);series.commit.fill(123456);anchor=119;openTrial(-1)});
    await p.waitForSelector('#trial[aria-busy="false"] #trialChart');
    await check(()=>trialResult.points.length===300&&!$('#trialSamples').open&&!$('#trialTable tbody tr')&&
      trialCanvas.getAttribute('role')==='slider'&&trialCanvas.getAttribute('aria-valuemax')==='300',
      'the independent trial snapshot has a keyboard-readable slider and no hidden table allocation');
    await p.waitForFunction(()=>!trialDialog.getAnimations().length);
    await check(()=>{
      const field=$('#trialFields [data-param="threshold"]'),start=field.getBoundingClientRect().top,initial=field.value;
      return [String(Number(initial)+.1),initial].every(value=>{
        field.value=value;field.dispatchEvent(new Event('input',{bubbles:true}));
        return trialDialog.getAttribute('aria-busy')==='true'&&Math.abs(field.getBoundingClientRect().top-start)<1;
      });
    },'repeated threshold edits keep the stepper at its original screen position while results are pending');
    await p.waitForSelector('#trial[aria-busy="false"] #trialChart');
    await check(()=>!trialDialog.style.minHeight,'completed trials release their temporary minimum height');
    await p.locator('#trialChart').focus();
    await key('Home');await key('PageUp');await key('ArrowRight');
    await check(()=>trialAt===11&&trialCanvas.getAttribute('aria-valuenow')==='12'&&
      trialCanvas.getAttribute('aria-valuetext')===$('#trialCursor').textContent&&
      $('#trialCursor').textContent.includes(preciseClock(trialResult.points[11][0],trialResult.crossDate)),
      'the trial announces the exact sample number, millisecond time, value and timer stage');
    await click('#trialSamples summary');
    await p.waitForSelector('#trialTable [aria-current]');
    await check(()=>{
      const table=$('#trialTable'),row=table.querySelector('tr[aria-current]'),value=trialResult.points[11][1];
      return table.tBodies[0].rows.length===20&&table.getAttribute('aria-rowcount')==='301'&&row.getAttribute('aria-rowindex')==='13'&&
        finite(value)&&row.cells[1].textContent===value+'%'&&value!==series.commit[pin]&&pin===117&&anchor===119;
    },'trial detail uses exact rule readings and the current trial row, independent of the frozen A–B monitor');
    await resize(320,568);await waitPaint();
    await p.locator('#trialScroll').focus();await key('Tab');await key('End');await key('PageUp');await waitPaint();
    await check(()=>document.activeElement.dataset.position==='279'&&trialAt===11&&$('#trialPage').value==='13'&&
      trialDialog.scrollWidth<=trialDialog.clientWidth+1&&$('#trialScroll').scrollWidth<=$('#trialScroll').clientWidth+1&&
      document.activeElement.getBoundingClientRect().top>=$('#trialTable thead th').getBoundingClientRect().bottom-1,
      'at 320px all trial columns fit, row focus crosses pages and leaves the cursor alone');
    await cleanShot('studio-trial-samples-320');
    await key('Enter');await waitPaint();
    await check(()=>{
      const frame=trialDialog.getBoundingClientRect(),rect=trialCanvas.getBoundingClientRect();
      return trialAt===279&&document.activeElement===trialCanvas&&rect.top>=frame.top&&rect.bottom<=frame.bottom&&
        $('#trialTable tr[aria-current] button').dataset.position==='279'&&pin===117&&anchor===119;
    },'a trial row returns focus to a visible chart at its exact index without affecting the monitor');
    // Delay just one response so the resize, dismissal and reopen are
    // deterministic even when the fixture answers in a single frame.
    const previous=await p.evaluate(async()=>{
      const original=api,stale=structuredClone(trialResult);
      let started;
      const dispatched=new Promise(resolve=>{started=resolve});
      const delayed=new Promise(resolve=>trialDialog.addEventListener('fixture-trial-ready',()=>resolve(stale),{once:true}));
      try{
        api=command=>{
          if(!command.startsWith('trial '))return original(command);
          started();return delayed;
        };
        evaluateTrial(true);await dispatched;return trialSerial;
      }finally{api=original}
    });
    await resize(320,330);await waitPaint();
    await check(()=>trialDialog.getBoundingClientRect().height<=innerHeight*.95+1&&trialDialog.getAttribute('aria-busy')==='true',
      'a smaller editing viewport caps the open trial even before recalculation finishes');
    await key('Escape');
    await p.waitForFunction(()=>!$('#trialTable tbody tr')&&!trialResult&&!trialDialog.style.minHeight);
    await p.setViewportSize(viewport);
    await p.evaluate(()=>openTrial(-1));
    await p.waitForSelector('#trial[aria-busy="false"] #trialChart');
    await p.evaluate(()=>trialDialog.dispatchEvent(new Event('fixture-trial-ready')));await waitPaint();
    ok(await p.evaluate(old=>trialSerial!==old&&trialResult.serial===trialSerial&&!trialDialog.style.minHeight&&
      !trialSamples.open&&!$('#trialTable tbody tr')&&!$('#useTrial').disabled,previous),
      'Escape and reopen discard both the delayed response and the previous dialog height');
    await key('Escape');
    await p.waitForFunction(()=>!trialResult);
    await check(async()=>{
      const original=api,t=new Date(2027,0,1,0,0,0,123).getTime(),before=JSON.stringify(config.brain);
      const points=[[t-9000,0,1,false,false,false],[t-7000,.000003,1,false,false,false],
        [t-7000,null,0,false,false,false],[t-7100,90.00001,2,false,false,false],
        [t,91.4,3,true,false,false],[t+1000,null,3,false,false,false],
        [t+2000,null,0,false,true,false],[t+7000,95.4,2,false,false,true]];
      const result={serial:964,points,valid:5,applicable:7,missing:1,repeats:1,skipped:1,opens:1,closes:1,atEnd:false};
      const ready=async()=>{while(trialDialog.getAttribute('aria-busy')==='true')await new Promise(requestAnimationFrame)};
      try{
        api=async command=>command.startsWith('trial ')?structuredClone(result):original(command);
        openTrial(-1);await ready();
        trialSamples.open=true;await new Promise(requestAnimationFrame);await new Promise(requestAnimationFrame);
        const rows=$('#trialTable').tBodies[0].rows,summary=$('#trialSummary').textContent;
        const accurate=!$('#trialOrder').hidden&&points.every((_,i)=>i===0||trialPlot.x(i)>trialPlot.x(i-1))&&
          rows[0].cells[1].textContent==='0%'&&rows[1].cells[1].textContent==='0.000003%'&&
          rows[3].textContent.includes('12/31')&&rows[4].textContent.includes('01/01')&&
          rows[5].cells[1].textContent==='未计入'&&rows[5].cells[2].textContent==='保持中'&&
          rows[6].cells[2].textContent==='解除'&&rows[7].cells[2].textContent.includes('漏采')&&
          ['缺测 1 次','重复读数 1 次','不适用 1 次'].every(msg=>summary.includes(msg));
        const box=trialCanvas.getBoundingClientRect();
        trialCanvas.dispatchEvent(new PointerEvent('pointerdown',{pointerType:'touch',isPrimary:true,button:0,
          clientX:box.left+trialPlot.x(3),clientY:box.top+trialPlot.bottom+18}));
        const tapped=trialAt===3&&$('#trialCursor').textContent.includes('90.00001%');
        evaluateTrial(true);
        trialCanvas.dispatchEvent(new KeyboardEvent('keydown',{key:'End'}));
        const busy=trialAt===3&&trialSamples.hidden&&!$('#trialTable tbody tr');
        await ready();
        const preserved=trialAt===3&&$('#trialTable tr[aria-current] button').dataset.position==='3';
        Object.assign(result,{serial:965,points:[],valid:0,applicable:0,opens:0,closes:0,missing:0,repeats:0,skipped:0});
        $('#refreshTrial').click();await ready();
        return accurate&&tapped&&busy&&preserved&&trialCanvas.hidden&&trialSamples.hidden&&!$('#trialTable tbody tr')&&
          !$('#trialCursor').textContent&&$('#trialSummary').textContent.includes('还没有记录')&&JSON.stringify(config.brain)===before;
      }finally{api=original;trialDialog.close()}
    },'trial order survives clock rollback, null readings keep the true timer stage, taps are exact and pending or empty snapshots cannot expose stale rows');
  }finally{
    await p.setViewportSize(viewport);
    await p.evaluate(()=>{
      $('#sampleInspector').close();trialDialog.close();trialDialog.dispatchEvent(new Event('fixture-trial-ready'));
      pause(false);changeGroup(0);
    });
  }
};
