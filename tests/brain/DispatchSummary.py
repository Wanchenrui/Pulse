"""Read only the CSV from an uninterrupted optional --dispatch experiment."""
import csv
import json
import math
from pathlib import Path
import statistics as st
import sys


def summary(path):
    with Path(path).open(encoding="utf-8-sig",newline="") as f:
        raw=list(csv.DictReader(f))
    if len(raw)!=24*4*18:
        raise ValueError("Expected exactly 24 blocks of four conditions with 18 measurements each")
    cells={}
    for row in raw:
        r={k:int(v) for k,v in row.items()}
        key=(r["block"],r["shared"],r["yielded"])
        if (r["taskCpu"]==r["backgroundCpu"])!=bool(r["shared"]) or r["quanta"]<=0:
            raise ValueError("Invalid placement or missing background data")
        if r["finishNs"]<r["wakeNs"] or r["finishNs"]<=0:
            raise ValueError("Invalid completion timestamp")
        cells.setdefault(key,[]).append(r)

    def quantile(xs,q):
        return sorted(xs)[math.ceil(len(xs)*q)-1]
    def metric(values):
        return [round(x,4) for x in (st.median(values),quantile(values,.95),quantile(values,.99),max(values))]
    def part(block,shared,yielded):
        rows=cells[block,shared,yielded]
        if sorted(r["index"] for r in rows)!=list(range(18)) or len(set(
            (r["slot"],r["taskCpu"],r["backgroundCpu"],r["quanta"],r["backgroundLateNs"]) for r in rows))!=1:
            raise ValueError("Broken burst sequence")
        return rows
    def collect(shared,yielded):
        bursts=[part(i,shared,yielded) for i in range(24)]
        readings=[r for block in bursts for r in block]
        if sorted(block[0]["slot"] for block in bursts)!=[k for k in range(4) for _ in range(6)]:
            raise ValueError("Unbalanced trial order")
        return dict(n=len(readings),blocks=len(bursts),
            finishMs=metric([r["finishNs"]/1e6 for r in readings]),
            wakeMs=metric([r["wakeNs"]/1e6 for r in readings]),
            overPeriod=sum(r["finishNs"]>10000000 for r in readings),
            startDelayMs=metric([block[0]["backgroundLateNs"]/1e6 for block in bursts]),
            quanta=sum(block[0]["quanta"] for block in bursts))

    def pair(shared):
        finish=[]
        throughput=[]
        for i in range(24):
            a,b=[part(i,shared,y) for y in range(2)]
            if a[0]["taskCpu"]!=b[0]["taskCpu"] or a[0]["backgroundCpu"]!=b[0]["backgroundCpu"]:
                raise ValueError("CPU mismatch")
            finish.append((st.mean(r["finishNs"] for r in b)-st.mean(r["finishNs"] for r in a))/1e6)
            throughput.append(100*(b[0]["quanta"]/a[0]["quanta"]-1))
        normal=collect(shared,0)
        lower=collect(shared,1)
        return dict(normal=normal,belowNormal=lower,
            blocksFaster=sum(v<0 for v in finish),blocksSlower=sum(v>0 for v in finish),
            medianPairedMeanFinishDeltaMs=round(st.median(finish),4),
            pairedMedianBackgroundChangePct=round(st.median(throughput),3),
            totalBackgroundChangePct=round(100*(lower["quanta"]/normal["quanta"]-1),3))
    if len(cells)!=96 or any(
        len(set(part(i,s,y)[0]["slot"] for s in range(2) for y in range(2)))!=4 or
        len(set(part(i,s,y)[0]["taskCpu"] for s in range(2) for y in range(2)))!=1
        for i in range(24)):
        raise ValueError("Missing a matched condition")
    return {"durationMs":200,"periodMs":10,"trials":len(raw),"warmupBlocksOmitted":1,
        "quantiles":["median","p95","p99","max"],"sameCore":pair(1),"separateCores":pair(0)}


if __name__=="__main__":
    print(json.dumps(summary(sys.argv[1]),indent=2))
