using System.Diagnostics;

namespace Pulse;

internal static partial class Checks
{
    private static void DirectPower()
    {
        const ulong units=0xA0E03, fine=0xA1003;
        const long utc=1700000000000,tick=18000;
        var cpu=new IntelRapl();
        IntelRapl.Reading Read(ulong value,long ms,ulong unit=units,long offset=0,long tickOffset=0) =>
            cpu.Observe(unit,value,utc+ms+offset,tick+ms+tickOffset,Stopwatch.Frequency*(ms+20000)/1000);
        Check(Read(1024,0).Info==IntelRapl.Waiting,"First energy counter only sets the baseline");
        var watts=Read(1024+737280,750);
        Check(watts.Watts==60&&watts.WindowMs==750&&watts.Delta==737280&&watts.Exponent==14,
            "RAPL 2^-14 J counts at a non-integral interval give a package mean in W");
        Check(watts.Valid(tick+3250,utc+3250)&&!watts.Valid(tick+3251,utc+3250)&&
            !watts.Valid(tick+3250,utc+3251)&&!watts.Valid(tick+749,utc+750)&&!watts.Valid(tick+750,utc+649),
            "Reject stale and future readings on either clock");
        Check(Read(0xffff0000,1750,fine).Info==IntelRapl.Discontinuous&&Read(0x10000,2750,fine).Watts==2,
            "ESU changes rebase, one unsigned 32-bit wrap is valid at 2^-16 J");
        cpu=default;Read(0xffff0000,0,fine);
        Check(Read(0,1000,fine).Watts==1&&Read(65536,2000,fine).Watts==1,
            "An exact crossing of zero is not a missing package");
        Check(Read(65536,3000,fine).Info==IntelRapl.Discontinuous&&Read(262144,4000,fine).Info==IntelRapl.Waiting,
            "A stuck counter and the catch-up read have no watt value");
        Check(Read(32,5000,fine).Info==IntelRapl.Discontinuous,"A reset far from wrap fails the physical bound");
        Check(Read(100,6000,0).Info==IntelRapl.BadUnit&&Read(200,7000,ulong.MaxValue).Info==IntelRapl.BadUnit&&
            Read(100,7000,0xA1F03).Info==IntelRapl.BadUnit&&Read(100,7000,0xA8E03).Info==IntelRapl.BadUnit&&
            Read(ulong.MaxValue,8000).Info==IntelRapl.BadCounter&&Read(1UL<<32,9000).Info==IntelRapl.BadCounter,
            "Unknown ESU, reserved bits, ambiguous multi-wrap and malformed status are rejected");
        Check(Read(0,0).Info==IntelRapl.Waiting&&Read(16384*1500,1000).Watts==1500&&
            Read(16384*3000+1,2000).Info==IntelRapl.Discontinuous,"Apply the power bound after converting energy");
        Read(1,0);
        Check(Read(123,100).Info==IntelRapl.Discontinuous&&Read(124,0).Info==IntelRapl.Discontinuous&&
            Read(125,15000).Info==IntelRapl.Discontinuous&&Read(16509,16000).Watts==1,
            "Short, backwards and resume intervals cannot create a spike");
        Check(Read(17500,17000,units,900).Info==IntelRapl.Discontinuous&&
            Read(18000,18000,units,900,800).Info==IntelRapl.Discontinuous,
            "Wall clock corrections and uptime discontinuities rebase the counter");
        cpu.Reset(IntelRapl.BadCounter);
        Check(Read(1,1000).Info==IntelRapl.Waiting,"A device reopen cannot reuse an old energy counter");
        var s=new Sample{CpuPower=70,CpuPowerStamp=utc-1000,CpuPowerSource=CpuPowerPoint.Gadget,
            CpuTemp=84,CpuStamp=utc-400,CpuSource=IntelDts.Source,Throttled=true};
        watts.Publish(s,tick+750,utc+750);
        Check(s.CpuPower==60&&s.CpuPowerStamp==utc+750&&s.CpuPowerSource==CpuPowerPoint.Rapl&&
            s.CpuPowerWindowMs==750&&s.CpuTemp==84&&s.CpuStamp==utc-400&&s.Throttled&&s.CpuSource==IntelDts.Source,
            "Direct power wins without changing any temperature, trip or thermal timestamp");
        watts.Publish(s,tick+1700,utc+1700);
        Check(s.CpuPowerStamp==utc+750&&s.PowerPoint(utc+1700)==new CpuPowerPoint(utc+750,750,CpuPowerPoint.Rapl),
            "Presenting an unchanged reading keeps the original end and duration");
        watts.Publish(s,tick+3251,utc+3251);
        Check(double.IsNaN(s.CpuPower)&&s.CpuPowerStamp==0&&s.CpuPowerWindowMs==0&&s.CpuPowerSource==IntelRapl.Stale&&
            s.CpuEnergyDelta==0&&s.CpuPowerElapsed==0&&s.PowerPoint(utc+3251)==default&&s.Throttled&&s.CpuStamp==utc-400,
            "Stale watts clear their own evidence only");
        var missing=IntelRapl.Reading.Failure(IntelRapl.BadCounter);
        s=new Sample{CpuPower=42.5,CpuPowerStamp=utc,CpuPowerSource=CpuPowerPoint.Gadget};
        missing.Publish(s,tick+3500,utc+3500);
        Check(s.CpuPower==42.5&&s.CpuStamp==0&&s.PowerPoint(utc+3500)==new CpuPowerPoint(utc,0,CpuPowerPoint.Gadget),
            "External watts keep the independent generation without granting temperature authority");
        missing.Publish(s,tick+3501,utc+3501);
        Check(double.IsNaN(s.CpuPower)&&s.CpuPowerStamp==0&&s.CpuPowerSource==IntelRapl.BadCounter,
            "Never keep an expired external export");
        s=new Sample{CpuPower=54,CpuPowerStamp=utc,CpuPowerSource="unknown"};
        missing.Publish(s,tick,utc);
        Check(double.IsNaN(s.CpuPower)&&s.CpuPowerStamp==0,"Unattributed watts are not a fallback");
        s=new Sample();
        watts.Publish(s,tick+750,utc+750);
        IntelDts.Reading.Failure(IntelDts.Stale).Publish(s,tick+750,utc+750);
        Check(s.CpuStamp==0&&double.IsNaN(s.CpuTemp)&&s.CpuPower==60&&s.CpuPowerStamp==utc+750,
            "Temperature failure cannot invalidate valid package energy");
        // Sweep every supported ESU through many partial intervals and wraps.
        bool valid=true;
        var rng=new Random(443);
        for(int esu=8;esu<=19;esu++)
        {
            cpu=default;
            long elapsed=0;
            uint value=0xfff00000;
            ulong unit=0xA0003UL|((ulong)esu<<8);
            Read(value,elapsed,unit);
            for(int i=0;i<1000;i++)
            {
                int dt=rng.Next(250,3501),power=rng.Next(1,1200);
                uint delta=(uint)Math.Round(Math.ScaleB(power,esu)*dt/1000);
                value=unchecked(value+delta);
                var r=Read(value,elapsed+=dt,unit);
                valid&=r.Info==null&&r.Delta==delta&&Math.Abs(power-r.Watts)<=Math.ScaleB(500.0/dt,-esu)+1e-8;
            }
        }
        Check(valid,"12,000 deterministic variable windows across supported energy scales");
    }
}
