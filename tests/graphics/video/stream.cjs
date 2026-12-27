'use strict';
// Replays only the generated testsrc2 clip. All requests, including the page,
// are fulfilled in process. There is no listener, user profile or live service.
const {chromium} = require('playwright');
const {readFileSync, writeFileSync, mkdirSync} = require('node:fs');
const {join, resolve} = require('node:path');
const {createHash} = require('node:crypto');
const {execFileSync} = require('node:child_process');
const {strict: assert} = require('node:assert');

function pack(input, ffmpeg, output) {
  execFileSync(ffmpeg, ['-hide_banner','-nostdin','-loglevel','error','-n','-i',input,
    '-an','-c:v','copy','-movflags','+empty_moov+frag_keyframe+default_base_moof',
    '-map_metadata','-1',output], {windowsHide:true});
  const data=readFileSync(output);
  const segments=[];
  let head=0, n=0;
  for(let i=0;i<data.length;) {
    const size=data.readUInt32BE(i), atom=data.toString('ascii',i+4,i+8);
    assert(size>=8 && i+size<=data.length,'Expected the test fixture with short ISO BMFF boxes');
    if(atom==='moof') {
      if(!n)segments.push(data.subarray(0,i));
      head=i;
      n++;
    }
    if(atom==='mdat'){
      assert(n===segments.length&&head>0,'Unexpected fragment order');
      segments.push(data.subarray(head,i+size));
      head=0;
    }
    i+=size;
  }
  assert.equal(segments.length,13,'Expected twelve 2-second video segments plus initialization');
  return segments;
}

async function replay(starve) {
  const v=document.querySelector('video'), kind='video/mp4; codecs="avc1.64002A"';
  if(!MediaSource.isTypeSupported(kind))throw Error('MSE H.264 High 4.2 is unavailable');
  const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));
  const event=(o,k)=>new Promise((resolve,reject)=>{
    const fail=()=>{clean();reject(Error('MSE error before '+k));};
    const done=()=>{clean();resolve();};
    const clean=()=>{o.removeEventListener(k,done);o.removeEventListener('error',fail);};
    o.addEventListener(k,done);
    o.addEventListener('error',fail);
  });
  const source=new MediaSource(), opened=event(source,'sourceopen');
  v.muted=true;
  v.src=URL.createObjectURL(source);
  await opened;
  const sb=source.addSourceBuffer(kind), segments=[], state=[], gaps=[];
  let start=performance.now(),q0,last,done=false,skips=0,previous;
  const t=()=>Math.round(performance.now()-start);
  const stats=()=>{
    const q=v.getVideoPlaybackQuality();
    return [q.totalVideoFrames,q.droppedVideoFrames,q.corruptedVideoFrames];
  };
  async function append(i){
    const blob=await fetch('/segment/'+i,{cache:'no-store'});
    if(!blob.ok)throw Error('Missing generated segment');
    const bytes=await blob.arrayBuffer();
    const added=event(sb,'updateend');
    sb.appendBuffer(bytes);
    await added;
    const end=sb.buffered.length?sb.buffered.end(sb.buffered.length-1):0;
    segments.push([i,t(),Math.round(v.currentTime*1000),Math.round(end*1000)]);
  }
  for(let i=0;i<=2;i++)await append(i);
  await v.play();
  if(v.videoWidth!==1920||v.videoHeight!==1080||document.hidden)throw Error('Missing visible 1080p video');
  start=performance.now();
  for(const k of ['waiting','playing','stalled','error','seeking','visibilitychange']){
    (k==='visibilitychange'?document:v).addEventListener(k,()=>state.push([k,t(),Math.round(v.currentTime*1000)]));
  }
  const playback=new Promise((resolve,reject)=>{
    const deadline=setTimeout(()=>reject(Error('Did not reach media time 21 s')),34000);
    const tick=(now,m)=>{
      if(m.mediaTime>=3){
        if(!q0)q0=stats();
        if(last!==undefined){
          gaps.push(Math.round((m.presentationTime-last)*1000)/1000);
          skips+=Math.max(0,m.presentedFrames-previous-1);
        }
        last=m.presentationTime;
        previous=m.presentedFrames;
      }
      if(m.mediaTime<21){v.requestVideoFrameCallback(tick);return;}
      done=true;
      clearTimeout(deadline);
      const [total,dropped,corrupt]=stats().map((x,i)=>x-q0[i]);
      const times=[...gaps].sort((a,b)=>a-b);
      const at=p=>times[Math.ceil(times.length*p)-1];
      v.pause();
      resolve({elapsedMs:t(),total,dropped,corrupt,skippedCallbacks:skips,segments,state,
        submission:{p50:at(.5),p99:at(.99),max:at(1),over100:times.filter(n=>n>100).length}});
    };
    v.requestVideoFrameCallback(tick);
  });
  // Normally the next fragment arrives with ~2 seconds still buffered.
  // With starvation, the sixth fragment is withheld until ~1 s after depletion.
  async function feed(){
    for(let n=3;n<=12&&!done;n++){
      const due=(n-2)*2;
      while(!done&&v.currentTime<due){await delay(20);if(t()>33000)throw Error('Segment clock stopped');}
      await delay(starve&&n===6?3050:[30,135,50,95][n%4]);
      if(!done)await append(n);
    }
    if(!done)source.endOfStream();
  }
  const [result]=await Promise.all([playback,feed()]);
  return result;
}

async function run(edge,out,segments,starve){
  const browser=await chromium.launch({executablePath:edge,headless:true,chromiumSandbox:true,
    args:['--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-sync']});
  try{
    const ctx=await browser.newContext({viewport:{width:1920,height:1080},deviceScaleFactor:1,offline:true,serviceWorkers:'block'});
    const page=await ctx.newPage(), cdp=await ctx.newCDPSession(page);
    let decoder=null;
    cdp.on('Media.playerPropertiesChanged',e=>{for(const p of e.properties)if(p.name==='kVideoDecoderName')decoder=p.value;});
    await cdp.send('Media.enable');
    const origin='https://pulse-fixture.invalid';
    await ctx.route('**/*',async r=>{
      const u=new URL(r.request().url());
      if(u.origin!==origin)return r.abort();
      if(u.pathname==='/')return r.fulfill({contentType:'text/html',
        body:'<!doctype html><body style="margin:0;background:#000"><video width="1920" height="1080" muted playsinline></video>'});
      const m=u.pathname.match(/^\/segment\/(\d+)$/);
      if(!m||!segments[Number(m[1])])return r.abort();
      return r.fulfill({contentType:'video/mp4',body:segments[Number(m[1])]});
    });
    await page.goto(origin+'/');
    const row=await page.evaluate(replay,starve);
    const report={starve,edge:browser.version(),decoder,...row};
    writeFileSync(out,JSON.stringify(report,null,2));
    console.log(starve?'starve':'steady',decoder,JSON.stringify({frames:row.total,drops:row.dropped,submission:row.submission,events:row.state}));
    assert(row.total>1000&&row.corrupt===0&&row.segments.length>=12);
    assert(!row.state.some(([s])=>s==='error'||s==='seeking'||s==='visibilitychange'));
    if(starve){
      assert(row.submission.max>650,'Missing injected buffer gap');
      assert(row.state.some(([k,,m])=>k==='waiting'&&m>9600&&m<10400),'Missing waiting event');
      assert(row.state.some(([k,t,m])=>k==='playing'&&m>9600&&m<10400&&t>10300),'Playback did not resume');
    }
    return report;
  } finally {await browser.close();}
}

(async()=>{
  const [edge,ffmpeg,folder,label,rounds='3']=process.argv.slice(2);
  assert(edge&&ffmpeg&&folder&&/^[a-zA-Z0-9_-]{1,40}$/.test(label||''),'Expected Edge, FFmpeg, folder and label');
  assert(/^[1-5]$/.test(rounds),'Choose 1 to 5 steady rounds');
  const src=resolve(folder,'pattern.mp4');
  const id=createHash('sha256').update(readFileSync(src)).digest('hex');
  const dest=resolve(folder,'stream-'+label+'-'+Date.now());
  mkdirSync(dest);
  const segments=pack(src,ffmpeg,join(dest,'fragmented.mp4'));
  const results=[];
  console.log('Output',dest);
  for(let i=0;i<=Number(rounds);i++){
    results.push(await run(edge,join(dest,'run-'+i+'.json'),segments,i===Number(rounds)));
    writeFileSync(join(dest,'summary.json'),JSON.stringify({label,sha256:id,rounds:results},null,2));
  }
  console.log('PASS fixture, playback completion and injected buffer gap. Check steady-frame counts separately.');
})().catch(e=>{console.error(e.message);process.exitCode=1;});
