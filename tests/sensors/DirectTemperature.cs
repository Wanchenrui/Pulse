namespace Pulse;

internal static partial class Checks
{
    private static void DirectTemperature()
    {
        const ulong target=100UL<<16;
        const ulong valid=0x80000000UL;
        const long utc=1470000,tick=9000;
        Check(IntelDts.Supports(0xb0671,0x41)&&IntelDts.Supports(0xb06f2,0x41),
            "Supported Raptor Lake desktop family and both CPUID sensor features");
        Check(!IntelDts.Supports(0xb0671,0x40)&&!IntelDts.Supports(0xb0671,1)&&
            !IntelDts.Supports(0x90672,0x41)&&!IntelDts.Supports(0xb0f71,0x41),
            "Other models, processor families and missing features are not assumed compatible");
        Check(IntelPackageReader.Resource(stackalloc byte[4068])&&!IntelPackageReader.Resource(stackalloc byte[10]),
            "Only the audited read-only module can be used");
        Check(IntelDts.Decode(target|(5UL<<24),valid|(56UL<<16)|2|4|1024,utc,tick,out var good) &&
            good.Celsius==44&&!good.Hot,"Ignore TCC offset, sticky log, external assertion and power limit flags");
        Check(IntelDts.Decode(95UL<<16,valid|(31UL<<16),utc,tick,out var lowTarget)&&lowTarget.Celsius==64,
            "Use live junction reference instead of a fixed chip maximum");
        Check(IntelDts.Decode(target,valid|1,utc,tick,out var hot)&&hot.Celsius==100&&hot.Hot,
            "Distance zero can be a real trip, including current package thermal status");
        Check(!IntelDts.Decode(target,0,utc,tick,out _)&&!IntelDts.Decode(target,ulong.MaxValue,utc,tick,out _)&&
            !IntelDts.Decode(target,0x380000,utc,tick,out _),"Never read an invalid result as 100 degrees");
        Check(!IntelDts.Decode(0,valid,utc,tick,out _)&&!IntelDts.Decode(255UL<<16,valid,utc,tick,out _)&&
            !IntelDts.Decode(target,valid|(100UL<<16),utc,tick,out _),"Reject unphysical sensor combinations");
        Check(!IntelDts.Decode(target,valid,0,tick,out _)&&!IntelDts.Decode(target,valid,utc,-1,out _),
            "Require monotonic and UTC sample identity");
        Check(good.Valid(tick+2500,utc+2500)&&!good.Valid(tick+2501,utc)&&!good.Valid(tick,utc+2501)&&
            !good.Valid(tick-1,utc)&&!good.Valid(tick,utc-101),"Both sample ages and backward jumps are checked");
        var s=new Sample {CpuSource="HWiNFO · DTS",CpuTemp=73,CpuStamp=utc-1000,Throttled=true};
        good.Publish(s,tick,utc);
        Check(s.CpuSource==IntelDts.Source&&s.CpuTemp==44&&s.CpuStamp==utc&&!s.Throttled,
            "Fresh direct pair wins without cross-source status mixing");
        good.Publish(s,tick+500,utc+500);
        Check(s.CpuStamp==utc,"A repeated presentation keeps the actual hardware time");
        var failure=IntelDts.Reading.Failure(IntelDts.Denied);
        failure.Publish(s,tick,utc);
        Check(s.CpuSource==IntelDts.Denied&&s.CpuStamp==0&&double.IsNaN(s.CpuTemp)&&!s.Throttled,
            "Driver refusal clears both old fields");
        s=new Sample {CpuSource="HWiNFO SM2 · DTS",CpuTemp=71,CpuStamp=utc,Throttled=true};
        failure.Publish(s,tick,utc);
        Check(s.CpuStamp==utc&&s.CpuTemp==71&&s.Throttled&&s.CpuSource=="HWiNFO SM2 · DTS",
            "Existing independent export still works when direct probe is absent");
        failure.Publish(s,tick+4001,utc+4001);
        Check(s.CpuStamp==0&&double.IsNaN(s.CpuTemp)&&!s.Throttled,"Do not keep a stale fallback");
        hot.Publish(s,tick+2501,utc+2501);
        Check(s.CpuStamp==0&&double.IsNaN(s.CpuTemp)&&!s.Throttled&&s.CpuSource==IntelDts.Stale,
            "Do not replay a stale package event");
    }
}
