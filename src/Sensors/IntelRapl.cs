#nullable enable
using System;
using System.Diagnostics;

namespace Pulse;

// Intel SDM Vol. 3B §16.10.1/3. The package counter reports joules in
// units of 2^-ESU. Only energy is measured. Watts are an interval mean.
// This is separate from DTS and never grants thermal-control authority.
internal struct IntelRapl
{
    internal const string Waiting="等待下一次封装能耗读数";
    internal const string Stale="CPU 封装功耗未更新";
    internal const string BadUnit="无法核验 RAPL 能量单位";
    internal const string BadCounter="未获得有效的封装能耗";
    internal const string Discontinuous="封装能耗不连续，正在重新采样";
    internal const string Delayed="封装能耗读取超时";
    internal const int MaxAgeMs=2500;

    internal readonly record struct Reading(long Utc,long Tick,uint Delta,int Exponent,long Elapsed,string? Info)
    {
        internal static Reading Failure(string reason)=>new(0,0,0,0,0,reason);
        internal double Watts=>Elapsed>0 ? Delta*(double)Stopwatch.Frequency/Elapsed/(1L<<Exponent) : double.NaN;
        internal int WindowMs=>(int)Math.Round(Elapsed*1000d/Stopwatch.Frequency);
        internal bool Valid(long now,long utc)=>Info==null && Tick>=0 && now-Tick is >=0 and <=MaxAgeMs &&
            Sample.ValidStamp(Utc,utc,MaxAgeMs) && Watts is >0 and <=1500;

        internal void Publish(Sample s,long now,long utc)
        {
            if(Valid(now,utc))
            {
                s.CpuPower=Watts;
                s.CpuPowerStamp=Utc;
                s.CpuPowerSource=CpuPowerPoint.Rapl;
                s.CpuPowerWindowMs=WindowMs;
                s.CpuEnergyDelta=Delta;
                s.CpuEnergyExponent=Exponent;
                s.CpuPowerElapsed=Elapsed;
                return;
            }
            s.CpuPowerWindowMs=s.CpuEnergyExponent=0;
            s.CpuEnergyDelta=0;
            s.CpuPowerElapsed=0;
            if(s.CpuPowerSource==CpuPowerPoint.Gadget && s.CpuPower is >=0 and <=1500 &&
                Sample.ValidStamp(s.CpuPowerStamp,utc,3500))return;
            s.CpuPower=double.NaN;
            s.CpuPowerStamp=0;
            s.CpuPowerSource=Info??(Utc==0?Waiting:Stale);
        }
    }

    private uint previous;
    private int exponent;
    private long stamp,tick,qpc;

    internal Reading Reset(string reason)
    {
        this=default;
        return Reading.Failure(reason);
    }

    internal Reading Observe(ulong units,ulong energy,long utc,long now,long at)
    {
        int esu=(int)(units>>8 & 31);
        // Bound supported desktop encodings. At 2^-19 J the entire
        // 32-bit counter still holds 8192 J, more than 3.5 s at 1500 W.
        if(esu is <8 or >19 || (units & ~0xF1F0FUL)!=0)return Reset(BadUnit);
        if(energy>uint.MaxValue || utc<=0 || now<0 || at<0)return Reset(BadCounter);
        uint current=(uint)energy;
        uint delta=unchecked(current-previous); // one natural wrap is valid
        long elapsed=at-qpc,wall=utc-stamp,uptime=now-tick;
        double ms=elapsed*1000d/Stopwatch.Frequency;
        bool first=stamp==0,changed=esu!=exponent;
        stamp=utc;tick=now;qpc=at;previous=current;exponent=esu;
        if(first)return Reading.Failure(Waiting);
        // QPC measures the interval. Wall time and uptime only veto a
        // clock correction, sleep/resume or a gap. Never assume exactly 1 s.
        if(changed || ms is <250 or >3500 || Math.Abs(wall-ms)>100 || Math.Abs(uptime-ms)>100)
            return Reading.Failure(Discontinuous);
        var result=new Reading(utc,now,delta,esu,elapsed,null);
        // A frozen counter or reset is not 0 W. Drop both ends of
        // a suspect interval so that a catch-up read cannot form a spike.
        return result.Watts is >0 and <=1500 ? result : Reset(Discontinuous);
    }
}
