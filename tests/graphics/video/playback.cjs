'use strict';
const { chromium } = require('playwright');
const { join } = require('node:path');
const { writeFileSync } = require('node:fs');
const { pathToFileURL } = require('node:url');
const round = x => Number(x.toFixed(4));
function stats(data) {
  if (!data.length) return null;
  const a = [...data].sort((a,b)=>a-b);
  const p = q => round(a[Math.max(0, Math.ceil(q * a.length) - 1)]);
  return {count:a.length, p50:p(.5), p95:p(.95), p99:p(.99), max:p(1),
    over25:a.filter(t=>t>25).length, over50:a.filter(t=>t>50).length, over100:a.filter(t=>t>100).length};
}

async function measure({warm,seconds}) {
  const v = document.getElementById('v');
  if (!v.requestVideoFrameCallback || !v.getVideoPlaybackQuality) throw Error('Missing playback APIs');
  const check = await navigator.mediaCapabilities.decodingInfo({type:'file', video:{
    contentType:'video/mp4; codecs="avc1.64002A"', width:1920,height:1080,bitrate:8000000,framerate:60}});
  const quality = () => {
    const q = v.getVideoPlaybackQuality();
    return {total:q.totalVideoFrames,dropped:q.droppedVideoFrames,corrupted:q.corruptedVideoFrames};
  };
  v.muted = true;
  await v.play();
  await new Promise(resolve => setTimeout(resolve, warm*1000));
  if (v.videoWidth!==1920 || v.videoHeight!==1080 || document.visibilityState!=='visible') throw Error('Video dimensions or page visibility incorrect');
  const events = {waiting:0,stalled:0,error:0,seeking:0,visibilitychange:0};
  for (const name of Object.keys(events)) (name==='visibilitychange'? document : v).addEventListener(name,()=>events[name]++);
  let first, prev, q0, skipped=0;
  const rows=[];
  return await new Promise((resolve,reject) => {
    const guard=setTimeout(()=>reject(Error('No video callback before watchdog deadline')), (seconds+8)*1000);
    function tick(now,m) {
      const current={now,m};
      if (!first) { first=current; q0=quality(); }
      else {
        const p=prev.m;
        skipped+=Math.max(0,m.presentedFrames-p.presentedFrames-1);
        rows.push([now-prev.now,m.presentationTime-p.presentationTime,m.expectedDisplayTime-p.expectedDisplayTime,
          (m.mediaTime-p.mediaTime)*1000,(m.processingDuration||0)*1000,m.presentedFrames-p.presentedFrames]);
      }
      prev=current;
      const elapsed=now-first.now;
      if (elapsed < seconds*1000) { v.requestVideoFrameCallback(tick); return; }
      clearTimeout(guard);
      const q=quality();
      v.pause();
      const total=q.total-q0.total,dropped=q.dropped-q0.dropped;
      resolve({dimensions:[v.videoWidth,v.videoHeight],viewport:[innerWidth,innerHeight],visible:document.visibilityState,
        declared:{supported:check.supported,smooth:check.smooth,powerEfficient:check.powerEfficient},
        videoDurationSec:v.duration,mediaRangeSec:[first.m.mediaTime,m.mediaTime],events,
        sampleMs:elapsed,qualityStart:q0,qualityEnd:q,total,dropped,corrupt:q.corrupted-q0.corrupted,
        estimatedPresentedFps:(total-dropped)*1000/elapsed,
        callbackFps:rows.length*1000/elapsed,presentedDelta:m.presentedFrames-first.m.presentedFrames,
        skippedCallbacks:skipped,rows});
    }
    v.requestVideoFrameCallback(tick);
  });
}

(async()=>{
  const [edge,fixture,output,seconds,warm]=process.argv.slice(2);
  const browser=await chromium.launch({executablePath:edge,headless:true,chromiumSandbox:true,
    args:['--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-sync',
      '--autoplay-policy=no-user-gesture-required']});
  try {
    const c=await browser.newContext({viewport:{width:1920,height:1080},deviceScaleFactor:1,offline:true});
    const page=await c.newPage();
    const cdp=await c.newCDPSession(page);
    const properties={};
    cdp.on('Media.playerPropertiesChanged',e=>{
      for(const p of e.properties) if(/^(kVideoDecoderName|kIsPlatformVideoDecoder|video_decoder|kResolution|kIsVideoDecryptingDemuxerStream)$/i.test(p.name)) properties[p.name]=p.value;
    });
    let mediaInspection=true;
    try { await cdp.send('Media.enable'); } catch { mediaInspection=false; }
    await page.goto(pathToFileURL(join(fixture,'pattern.html')).href);
    const r=await page.evaluate(measure,{warm:Number(warm),seconds:Number(seconds)});
    const control=await browser.newBrowserCDPSession();
    const {gpu}=await control.send('SystemInfo.getInfo');
    const environment={edge:browser.version(),playwright:require('playwright/package.json').version,
      devices:gpu.devices.map(d=>({device:d.deviceString,driver:d.driverVersion})),
      videoDecode:gpu.featureStatus?.video_decode,gpuCompositing:gpu.featureStatus?.gpu_compositing,
      mediaInspection,properties,mode:'headless, offline page, ephemeral profile, no forced graphics backend'};
    const rows=r.rows;delete r.rows;
    const columns=['callbackGapMs','submissionGapMs','expectedDisplayGapMs','mediaGapMs','processingMs','frameDelta'];
    const summary=Object.fromEntries(columns.slice(0,5).map((key,i)=>[key,stats(rows.map(row=>row[i]))]));
    writeFileSync(output,JSON.stringify({environment,...r,...summary,columns,rows:rows.map(row=>row.map(round))})+'\n');
    console.log(JSON.stringify({environment,total:r.total,dropped:r.dropped,estimatedPresentedFps:round(r.estimatedPresentedFps),
      callbacks:summary.callbackGapMs,submission:summary.submissionGapMs,events:r.events}));
  } finally { await browser.close(); }
})().catch(e=>{console.error(e.message);process.exitCode=1;});
