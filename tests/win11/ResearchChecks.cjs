"use strict";
// Pure calculations and serialization against the actual closed-over Studio
// functions. No browser, sensor, installed application or test service is needed.
const vm=require('node:vm'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const file=path.resolve(__dirname,'../../web/research.js');
const code=fs.readFileSync(file,'utf8'),marker='function appendIntervalStats(';
assert.equal(code.split(marker).length,2,'Expected one interval entry point');
const metrics={cpu:['CPU','%'],gpu:['GPU','%'],p99:['前台 P99','ms'],gpuPower:['显卡功耗','W'],cpuPower:['CPU 功耗','W']};
const context={
  window:{},series:{},range:'fast',archive:null,labels:metrics,
  finite:Number.isFinite,num:(v,d)=>String(+v.toFixed(d)),digits:()=>1,
  unit:id=>metrics[id][1],label:id=>metrics[id][0],clock:String,gameStepText:()=>'间隔中位数 1 秒',
  esc:s=>String(s).replaceAll('<','&lt;'),eventReplay:()=>!!context.archive&&!context.archive.game,
  frameLimits:()=>[1,2],keys:()=>['cpu','gpu','p99'],muted:new Set(['gpu']),
  Blob:class {constructor(parts){context.download=parts.join('')}},
  URL:{createObjectURL:()=>'blob:test',revokeObjectURL:()=>{}},setTimeout:fn=>fn(),
  document:{createElement:()=>({click(){context.filename=this.download}})},toast:msg=>{context.message=msg}
};
// Inject accessors into the test VM only. Execute the whole script so that a
// helper added outside the interval block cannot be silently omitted.
vm.runInNewContext(code.replace(marker,
  'globalThis.probe={distribution,pearson,pairSamples,selectionSummary,distributionView,sampleSource,csvText,csvCell,saveCsv,'+
  'pin:v=>{baseline=v},view:v=>{showReference=v},pro:v=>{proMode=v}};\n  '+marker),context,{filename:file});
const {distribution,pearson,pairSamples,selectionSummary,distributionView,sampleSource,csvText,csvCell,saveCsv,pin,view,pro}=context.probe;
const close=(actual,expected)=>assert.ok(Number.isFinite(actual)&&Math.abs(actual-expected)<1e-12,
  'Expected '+actual+' to be within 1e-12 of '+expected);

const input=[4,null,0,2,1,NaN,3,undefined,Infinity],before=input.slice();
const stats=distribution(input);
assert.deepEqual(input,before);
assert.equal(stats.n,5);close(stats.mean,2);close(stats.p95,3.8);close(stats.sigma,Math.SQRT2);close(stats.iqr,2);
const empty=distribution([null,NaN,undefined,Infinity]);
assert.deepEqual({...empty},{n:0,mean:null,p95:null,sigma:null,iqr:null});
assert.deepEqual({...distribution([7])},{n:1,mean:7,p95:7,sigma:0,iqr:0});
console.log('PASS finite observations, real zeroes, linear quantiles, population sigma, empty and singleton series');

const x=[1,2,3,null,5,6,7,8],y=[-1,-2,null,-4,-5,NaN,-7,-8];
const paired=pearson(x,y);
assert.equal(paired.n,5);close(paired.r,-1);
const short=pearson(x,y.slice(0,-1));
assert.equal(short.n,4);assert.equal(short.r,null);assert.match(short.reason,/不足/);
const fixed=pearson(x,x.map(()=>0));
assert.equal(fixed.r,null);assert.match(fixed.reason,/常量/);
close(pearson([-2,-1,0,1,2],[4,1,0,1,4]).r,0);
const large=Array.from({length:300},(_,i)=>1e12+i/1024);
const tiny=large.map((_,i)=>i*1e-12);
close(pearson(large,tiny).r,1);close(pearson(tiny,large).r,1);
close(distribution(large).sigma,Math.sqrt((300*300-1)/12)/1024);
console.log('PASS pairwise deletion, minimum of five, constant inputs, zero correlation and disparate numeric scales');

for(const magnitude of [1e-180,1e200]){
  const tiny=[0,1,2,3,4,5].map(v=>v*magnitude);
  close(pearson(tiny,[1,2,3,4,5,6]).r,1);
  close(pearson(tiny,tiny.slice().reverse()).r,-1);
  const scaled=distribution(tiny);
  close(scaled.mean/magnitude,2.5);close(scaled.sigma/magnitude,Math.sqrt(35/12));
  close(scaled.p95/magnitude,4.75);close(scaled.iqr/magnitude,2.5);
}
const inputX=[1,2,3,4,5,6,7,8,9,10],inputY=[1,null,3,4,null,6,7,8,9,-10];
const tested=pairSamples(inputX,inputY,8);
assert.deepEqual(Array.from(tested.points,p=>p.index),[8,10,11,13,14,15,16,17]);
assert.equal(tested.points[tested.largest].index,17);
close(tested.points[tested.largest].without.r,1);
close(tested.all.r,pearson(inputX,inputY).r);
assert.deepEqual(inputY,[1,null,3,4,null,6,7,8,9,-10]);
const sensitive=pairSamples([1,1,1,1,1,2],[2,2,2,2,2,3],0);
close(sensitive.all.r,1);
assert.deepEqual(Array.from(sensitive.undefinedAfter),[5]);
assert.equal(sensitive.points[5].without.r,null);assert.equal(sensitive.largest,-1);
assert.equal(pairSamples([null,1,2,3,4,5],[1,1,2,3,4,5],0).largest,-1);
assert.equal(pairSamples([0,1],[null,null],2).points.length,0);
console.log('PASS scattered pairs retain index, extremes, missing rows, influence and undefined leave-one-out values');

const t=Date.UTC(2026,11,31,23,59,59,475);
context.series={time:[t,t+1000,t+2000,t+3000],cpu:[3,0,6,9],gpu:[1,2,3,4],
  cpuPower:[0,73.25,null,24.25],cpuPowerStamp:[t-170,t+820,t+1820,t+2870],
  cpuPowerWindowMs:[0,835,1050,850],cpuPowerSource:['HWiNFO Gadget','Intel RAPL · PawnIO','unknown','模拟封装功耗'],
  p99:[null,2.125,null,8],gpuPower:[102,114,109,122],gpuPowerStamp:[t-300,t+700,0,t+2800],
  room:[null,.0000390625,0,null],signals:[99,0,null,1]};
const source=[[3,0,6,9],[1,2,3,4]],base=selectionSummary(['cpu','gpu'],source,0,3);
pin(base);
source[0][0]=900;
assert.equal(base.rows[0].mean,4.5);
const next=selectionSummary(['gpu','cpu','p99'],[[2,3,4,5],[9,6,12,15],[null,null,null,null]],0,3);
let html=distributionView(next);
assert.match(html.badge,/百分点/);
assert.match(html.table,/基线 2.5 %，差值 \+1 个百分点/);
assert.match(html.table,/基线 4.5 %，差值 \+6 个百分点/);
assert.match(html.table,/有效 0\/4 · 基线 —/);
view(true);
assert.match(distributionView(next).badge,/基线原值/);
context.range='slow';
assert.match(distributionView(selectionSummary(['cpu'],[source[0]],0,3)).badge,/口径不同/);
context.range='fast';
metrics.cpu[0]='<重映射>';
html=distributionView(selectionSummary(['cpu'],[source[0]],0,3));
assert.match(html.badge,/没有当前通道/);assert(!html.table.includes('<重映射>'));
metrics.cpu[0]='CPU';pin(null);
console.log('PASS baseline retained as a snapshot, reordered and missing channels, percentage points, source and label changes');

assert.equal(csvCell(-2.13),'-2.13');
assert.equal(csvCell('  =cmd'),"'  =cmd");
assert.equal(csvCell('name,"x"\n'),'"name,""x""\n"');
const read=text=>{
  assert(text.startsWith('\uFEFFTimeISO,TimeLocal,'));
  const [head,...rows]=text.slice(1).split('\r\n').map(line=>line.split(','));
  rows.forEach(row=>assert.equal(row.length,head.length));
  return rows.map(row=>Object.fromEntries(head.map((name,i)=>[name,row[i]])));
};
context.window.PulseResearch.exportCsv();
let rows=read(context.download);
assert.equal(rows.length,2);assert.equal(rows[0].TimeISO,new Date(t+1000).toISOString());
assert(!Object.hasOwn(rows[0],'GPU (%)'));assert.equal(rows[0]['CPU (%)'],'0');
assert.equal(rows[0].SignalMask,'0');assert.equal(rows[1].SignalMask,'');
assert.equal(rows[0].CommitHeadroomGiB,'0.0000390625');assert.equal(rows[1].CommitHeadroomGiB,'0');
assert.equal(rows[1]['前台 P99 (ms)'],'');assert.equal(rows[0].SampleKind,'sample-1s');
pro(true);context.window.PulseResearch.exportCsv();
rows=read(context.download);
assert.equal(rows[0]['GPU (%)'],'2');assert.match(context.filename,/^Pulse-data-full-/);
assert.equal(rows[0].GpuPowerSensorISO,new Date(t+700).toISOString());assert.equal(rows[1].GpuPowerSensorISO,'');
assert.equal(rows[0].CpuPowerSensorISO,new Date(t+820).toISOString());
assert.equal(rows[0].CpuPowerWindowMs,'835');assert.equal(rows[0].CpuPowerSource,'Intel RAPL · PawnIO');
assert.equal(rows[1].CpuPowerSensorISO,'');assert.equal(rows[1].CpuPowerWindowMs,'');assert.equal(rows[1].CpuPowerSource,'');
const energy=read(csvText(0,3,['cpuPower']));
assert.equal(energy[0]['CPU 功耗 (W)'],'0');assert.equal(energy[0].CpuPowerWindowMs,'');
assert.equal(energy[0].CpuPowerSource,'HWiNFO Gadget');assert.equal(energy[0].CpuPowerSensorISO,new Date(t-170).toISOString());
assert(!Object.hasOwn(energy[0],'GpuPowerSensorISO'));
console.log('PASS independent CPU sensor time, measured duration and provenance, including external zero and a missing sample');
saveCsv(0,3,['cpu'],true);
rows=read(context.download);
assert.equal(rows.length,4);assert.match(context.filename,/^Pulse-data-selection-/);
assert(!Object.hasOwn(rows[0],'GPU (%)'));assert(!Object.hasOwn(rows[0],'GpuPowerSensorISO'));
console.log('PASS inclusive window and selection CSV, active versus full channels, BOM, quoted labels, blanks and precision');

context.range='slow';assert.equal(sampleSource().kind,'mean-5s');
context.archive={game:true,logged:true};assert.equal(sampleSource().kind,'game-log');
context.archive.logged=false;assert.equal(sampleSource().kind,'game-sample');
context.archive={offsetMs:{cpu:[0,9999,10000,null],p99:[null,5011,9999,5000]}};
context.series.commitStamp=[null,t+42,null,null];
rows=read(csvText(0,3,['cpu','p99']));
assert.equal(rows[0].SampleKind,'event-10s-midpoint');
assert.equal(rows[0].cpuTimeISO,new Date(t-5000).toISOString());
assert.equal(rows[1].cpuTimeISO,new Date(t+5999).toISOString());
assert.equal(rows[2].cpuTimeISO,'');assert.equal(rows[3].cpuTimeISO,'');
assert.equal(rows[1].p99TimeISO,new Date(t+1011).toISOString());
assert.equal(rows[2].p99TimeISO,'');assert.equal(rows[1].CommitTimeISO,new Date(t+42).toISOString());
metrics.commit=['内存提交','%'];context.series.commit=[95,79,90,94];
const pairCsv=csvText(0,3,['cpu','commit'],[1,3]);
const names=pairCsv.slice(1).split('\r\n')[0].split(',').map(s=>s.toLowerCase());
assert.equal(new Set(names).size,names.length);
assert.equal(names.filter(s=>s==='committimeiso').length,1);
const points=read(pairCsv);
assert.equal(points.length,2);
assert.equal(points[0].CommitTimeISO,new Date(t+42).toISOString());
assert.equal(points[1]['内存提交 (%)'],'94');assert.equal(points[1].TimeISO,new Date(t+3000).toISOString());
context.series.time[0]=null;
rows=read(csvText(0,0,['cpu']));
assert.equal(rows[0].TimeISO,'');assert.equal(rows[0].TimeLocal,'');assert.equal(rows[0].cpuTimeISO,'');
console.log('PASS slow and replay sample kinds, event midpoint versus exact readings, missing and out-of-range timestamps');
