"use strict";
const vm=require('node:vm'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const code=fs.readFileSync(path.resolve(__dirname,'../../web/studio.js'),'utf8');
new vm.Script(code);
const excerpt=(start,end)=>code.slice(code.indexOf(start),code.indexOf(end,code.indexOf(start)));
const context={elements:{},fixture:{}};
context.document={querySelector:id=>context.elements[id]??=( {} )};
vm.createContext(context);
vm.runInContext([code.split('\n').slice(0,12).join('\n'),excerpt('function aetherOf','function ensureHorizon'),
  excerpt('function renderAetherStrip','function details'),excerpt('function cause()','async function audit()')].join('\n'),context);
const perform=(sample,aether)=>{
   context.fixture={sample:{sceneName:'测试',brainDetail:'<img>',sceneReason:'',...sample},aether};
   vm.runInContext('var model=fixture,history=[],liveSample=null,liveAether=null; cause();renderAetherStrip();',context);
   const text=context.elements['#auditSummary'].textContent,reason=context.elements['#reason'].innerHTML,strip=context.elements['#aetherStrip'].innerHTML;
   assert(!reason.includes('<img>') && reason.includes('&lt;img&gt;'));
   return {text,reason,strip};
};
let result=perform({leases:9,shieldedCount:9,packingCount:0,governorRatePct:100,governorActive:false});
assert(result.text.includes('CPU 让路 0 · 反抢占 0 · 内存 9 · 待恢复 0')&&result.strip.includes('0 / 9'));
console.log('PASS memory-only actions never shown as CPU packing');
result=perform({leases:10},{authority:'Active',packingCount:4,antiHijackCount:2,shieldedCount:3,pendingCount:1,governorActive:true,governorRatePct:74,verifiedBlocks:5,verifying:true});
assert(result.text.includes('CPU 让路 4 · 反抢占 2 · 内存 3 · 待恢复 1') && result.reason.includes('74%') && result.reason.includes('核验 5/47'));
console.log('PASS live counters override old sample and show active rate and evidence');
result=perform({governorRatePct:75,waitingBaseline:true},{governorActive:false});
assert(result.reason.includes('未限速') && result.reason.includes('等待稳定基线') && !result.reason.includes('作业限速 75%'));
console.log('PASS actual governor status takes precedence over cached percentage');
result=perform({leases:0,verifying:true,verifiedBlocks:9});
assert(result.reason.includes('核验 9/47'));
console.log('PASS status fallback and string escaping');
