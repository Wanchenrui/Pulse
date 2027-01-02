'use strict';
// Exercise a disposable copy, never a production process or an existing profile.
const assert=require('node:assert/strict');
const fs=require('node:fs'),path=require('node:path'),{spawn}=require('node:child_process');
const {setTimeout:delay}=require('node:timers/promises');
const {chromium}=require('playwright');
const [source,checks,version]=process.argv.slice(2);
assert.equal(path.basename(source),'Pulse.StudioDemo.exe');
fs.mkdirSync(checks,{recursive:true});
const stage=fs.mkdtempSync(path.join(checks,'run-')),data=path.join(stage,'demo-data');
const exe=path.join(stage,path.basename(source)),view=path.join(data,'studio-view.json');
fs.copyFileSync(source,exe,fs.constants.COPYFILE_EXCL);
const runs=[],failures=[];
let browser,requests=0,external=0;
const check=(pass,message)=>{assert.ok(pass,message);console.log('PASS  '+message)};

function checkExecutable(){
  const bytes=fs.readFileSync(exe);
  const pe=bytes.readUInt32LE(0x3c),optional=pe+24;
  // PE32+ x64, Windows GUI subsystem and no CLR runtime header.
  check(bytes.readUInt32LE(pe)===0x4550&&bytes.readUInt16LE(pe+4)===0x8664&&
    bytes.readUInt16LE(optional)===0x20b&&bytes.readUInt16LE(optional+68)===2&&
    bytes.readUInt32LE(optional+112+14*8)===0,'Native x64 GUI executable has no console subsystem');
}

function launch(args=['--no-browser']){
  const proc=spawn(exe,args,{cwd:stage,windowsHide:true,stdio:'ignore'});
  const run={proc};
  run.exit=new Promise(resolve=>{
    proc.once('error',error=>{run.error=error;resolve(-1)});
    proc.once('exit',resolve);
  });
  runs.push(run);
  return run;
}
async function finish(run,expected=0){
  const started=Date.now();
  if(run.context)await run.context.close();
  const code=await Promise.race([run.exit,delay(15000,'timeout',{ref:false})]);
  if(run.error)throw run.error;
  assert.equal(code,expected,'Unexpected exit or 15 s shutdown timeout');
  if(run.session)assert.ok(!fs.existsSync(run.session),'Session path left on disk');
  run.closed=true;
  if(expected===0)console.log('PASS  Session closed in '+(Date.now()-started)+' ms, launch file removed');
}
async function open(){
  const run=launch();
  let url='';
  for(let i=0;i<300;i++){
    if(run.error)throw run.error;
    if(run.proc.exitCode!==null)throw Error('Premature demo exit '+run.proc.exitCode);
    if(fs.existsSync(data)){
      const folder=fs.readdirSync(data).find(name=>name.startsWith('session-'+run.proc.pid+'-'));
      if(folder){
        run.session=path.join(data,folder);
        try{url=fs.readFileSync(path.join(run.session,'test-data','test-url'),'utf8')}catch{}
        if(/^http:\/\/127\.0\.0\.1:\d+\/#[A-F0-9]{64}$/.test(url))break;
      }
    }
    await delay(50);
  }
  assert.ok(/^http:\/\/127\.0\.0\.1:\d+\/#[A-F0-9]{64}$/.test(url),'Missing local session URL');
  run.origin=new URL(url).origin;
  const context=run.context=await browser.newContext({
    locale:'zh-CN',viewport:{width:1340,height:930},colorScheme:'light',serviceWorkers:'block'
  });
  // Mimic an old Studio origin without ever opening a real browser profile.
  await context.addInitScript(()=>{
    localStorage.setItem('pulse-night','true');
    localStorage.setItem('pulse-pro','true');
  });
  const own=address=>new URL(address).origin===run.origin;
  await context.route(address=>!own(address),route=>{external++;return route.abort()});
  context.on('request',request=>{
    requests++;
    if(!own(request.url()))failures.push('Request outside the session origin');
  });
  const page=run.page=await context.newPage();
  page.setDefaultTimeout(12000);
  page.on('pageerror',error=>failures.push(error.message));
  page.on('response',response=>{if(response.status()>=400)failures.push('HTTP '+response.status())});
  await page.goto(url,{waitUntil:'domcontentloaded'});
  await page.waitForFunction(()=>connected&&model?.tick>=1501);
  check(await page.evaluate(()=>tab===0&&model.demo&&model.testing&&!model.updateView&&location.hash===''&&
    document.title.includes('模拟体验')&&$('#state').textContent==='模拟体验'&&model.sample.sceneName.includes('模拟')&&
    model.sample.cpuSource.includes('模拟')&&series.time.length===300&&series.time.every((t,i,a)=>!i||a[i-1]<t)&&
    model.config.revision===1&&model.config.profiles[0].name==='日常'&&!model.sample.negativeFeedback),
    'Monitor opens with synthetic history, clean settings and a visible demo label');
  return run;
}
async function main(){
  checkExecutable();
  // A blocked data directory must produce a silent failure in headless mode.
  fs.writeFileSync(data,'test',{flag:'wx'});
  await finish(launch(),1);
  assert.equal(fs.readFileSync(data,'utf8'),'test');
  fs.unlinkSync(data);
  await finish(launch(['--fixture']),2);
  check(!fs.existsSync(data),'Unwritable data and fixture-only arguments fail without a browser');
  browser=await chromium.launch({channel:'msedge',headless:true,args:[
    '--disable-gpu','--disable-extensions','--disable-background-networking','--no-first-run',
    '--no-default-browser-check','--mute-audio','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1'
  ]});
  const first=await open(),p=first.page;
  if(process.argv.includes('--endurance'))await require('./Endurance.cjs')({p,stage,failures});
  check(await p.evaluate(()=>!StudioView.options.research&&StudioView.options.appearance==='system'),
    'Legacy preferences from a reused origin cannot enter the demo');
  await p.screenshot({path:path.join(stage,'monitor.png'),animations:'disabled'});
  const initial=await p.evaluate(()=>model.tick);
  await p.waitForFunction(t=>model.tick>t,initial);
  check(await p.evaluate(async()=>{
    const account=await api('charge'),logs=await api('audit'),history=await api('lastgame');
    return account.rows[0].name==='simulation.exe'&&account.machine.processes===219&&
      logs[0].result.includes('模拟')&&history.samples>=300;
  }),'Live stream, accounting, audit and session history all use the sample source');
  await p.click('#paper');
  await p.click('#proToggle');
  await p.click('#customTracksBtn');
  await p.click('[data-research-preset="stutter"]');
  await p.click('#favoriteTracks');
  await p.keyboard.press('Escape');
  await p.keyboard.press('Control+k');
  await p.fill('#cmdInput','运行解读');
  await p.keyboard.press('Enter');
  await p.waitForSelector('#guideNow:visible');
  check(await p.locator('#guideStamp').innerText().then(t=>t.includes('模拟快照')),'The interpretation explicitly identifies a synthetic snapshot');
  await p.keyboard.press('Escape');
  await p.evaluate(()=>StudioView.persist({restoreTracks:true,tracks:['cpu','gpu']}));
  for(let i=0;i<60;i++){
    if(fs.existsSync(view)&&JSON.parse(fs.readFileSync(view,'utf8')).restoreTracks)break;
    await delay(50);
  }
  const saved=JSON.parse(fs.readFileSync(view,'utf8'));
  check(saved.appearance==='dark'&&saved.research&&saved.restoreTracks&&saved.tracks.join(',')==='cpu,gpu',
    'Theme, research mode and custom tracks recorded only in demo-data');
  check(saved.recentCommands.join()==='explain'&&saved.favoriteTracks.length===1&&
    saved.favoriteTracks[0].join()==='fps,low,p99,dpc,cpu,gpu'&&!JSON.stringify(saved).includes('运行解读'),
    'Favorite order and stable command ID persist without search text');
  await p.reload({waitUntil:'domcontentloaded'});
  await p.waitForFunction(()=>connected&&model?.demo);
  check(await p.evaluate(()=>tab===0&&window.customMetricIds?.join(',')==='cpu,gpu'&&
    document.documentElement.dataset.pro==='true'&&document.documentElement.dataset.night==='true'),
    'Reload resumes the authenticated page and its presentation choices');
  await p.screenshot({path:path.join(stage,'research.png'),animations:'disabled'});
  await p.click('nav [data-tab="4"]');
  await p.waitForFunction(()=>versionInfo&&!versionPending);
  check(await p.evaluate(async expected=>{
    const report=await api('checkupdate');
    return report.current===expected&&!report.enabled&&!report.canInstall&&!report.latest&&!report.url&&
      report.state==='idle'&&['checkUpdate','installUpdate','newVersion','releaseLink'].every(id=>$('#'+id).hidden)&&
      $('#updateMessage').textContent.includes('模拟');
  },version),'Update surface matches the build version and never offers a download');
  await p.screenshot({path:path.join(stage,'version.png'),animations:'disabled'});
  check(await p.evaluate(async()=>{
    const cfg=await api('config');
    cfg.profiles[0].name='仅这次演示';
    const result=await api('save '+JSON.stringify(cfg));
    await api('stutter');
    return result.revision===2&&(await api('config')).profiles[0].name==='仅这次演示';
  }),'Simulated settings and feedback commands succeed in memory');
  const second=await open();
  check(first.origin!==second.origin&&await second.page.evaluate(()=>StudioView.options.research&&
    StudioView.options.appearance==='dark'&&window.customMetricIds?.join(',')==='cpu,gpu'),
    'Concurrent ports share view preferences without sharing a configuration');
  await finish(first);
  check(await second.page.evaluate(async()=>(await api('config')).revision===1),
    'Closing one session leaves the other responsive');
  await finish(second);
  const third=await open();
  check(await third.page.evaluate(()=>StudioView.options.research&&document.documentElement.dataset.night==='true'&&
    window.customMetricIds?.join(',')==='cpu,gpu'),'Fresh launch restores preferences after all prior sessions exited');
  await third.page.keyboard.press('Control+k');
  check(await third.page.evaluate(()=>$('#cmdOption0').textContent.includes('最近使用')&&
    $('#cmdOption0').textContent.includes('运行解读')&&StudioView.options.favoriteTracks[0].join()==='fps,low,p99,dpc,cpu,gpu'&&
    !$('#shortcuts').open&&!dirty),'New process and browser restore favorites and recent commands without executing them');
  await third.page.keyboard.press('Escape');
  await finish(third);
  assert.deepEqual(fs.readdirSync(data),['studio-view.json']);
  assert.deepEqual(failures,[]);
  check(!external&&requests>0,requests+' requests, zero external requests or page errors');
  console.log('Evidence  '+stage);
}
main().catch(error=>{
  process.exitCode=1;
  console.error(String(error.stack||error).replace(/[A-F0-9]{64}/g,'[redacted]'));
}).finally(async()=>{
  if(browser)await browser.close().catch(()=>{});
  await Promise.allSettled(runs.filter(r=>!r.closed).map(r=>r.exit));
});
