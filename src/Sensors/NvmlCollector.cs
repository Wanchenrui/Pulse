#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Pulse;

internal struct GpuReading
{
    internal double Load=double.NaN, Temperature=double.NaN, Power=double.NaN, Clock=double.NaN, MemoryClock=double.NaN;
    internal double Used=double.NaN, Total=double.NaN, MemoryTemp=double.NaN, Encoder=double.NaN, Decoder=double.NaN;
    internal double Fan=double.NaN, Rpm=double.NaN, Reasons=double.NaN;
    internal string Limits="";
    public GpuReading() { }
    internal readonly void Publish(Sample s,bool lite=false,long stamp=0)
    {
        if(double.IsFinite(Temperature))
        {
            if(lite)
            {
                if(!double.IsFinite(s.GpuTemp)) {s.GpuTemp=Temperature;s.GpuTempStamp=stamp;s.GpuSource="WDDM";}
                else s.GpuSource="HWiNFO + WDDM";
            }
            else
            {
                s.GpuTemp=Temperature;
                s.GpuTempStamp=stamp;
                s.GpuSource=double.IsNaN(MemoryTemp) && double.IsFinite(s.VramTemp) ? "NVML · 显存结温来自 HWiNFO" : "NVML";
            }
        }
        if(double.IsFinite(Load)) {s.Gpu=Load;s.GpuLoadStamp=stamp;}
        if(double.IsFinite(Power)) {s.GpuPower=Power;s.GpuPowerStamp=stamp;}
        if(double.IsFinite(Clock)) s.GpuMHz=Clock;
        if(double.IsFinite(MemoryClock)) s.MemMHz=MemoryClock;
        if(double.IsFinite(Used)) {s.VramUsed=Used;s.VramTotal=Total;}
        if(double.IsFinite(MemoryTemp)) s.VramTemp=MemoryTemp;
        if(double.IsFinite(Encoder)) s.NvEnc=Encoder;
        if(double.IsFinite(Decoder)) s.NvDec=Decoder;
        if(double.IsFinite(Fan)) s.Fan=Fan;
        if(double.IsFinite(Rpm)) s.FanRpm=Rpm;
        if(double.IsFinite(Reasons))
        {
            s.GpuThrottleObserved=true;
            s.GpuLimitMask=Reasons;
            s.GpuLimit=Limits;
            s.GpuThrottled |= ((ulong)Reasons & 0x60)!=0;
        }
    }
}

/// <summary>
/// The single local NVIDIA device, via the System32 driver only. All symbols are optional
/// except init/shutdown, device handle and temperature. There are no control functions.
/// </summary>
internal sealed unsafe class NvmlCollector : IDisposable
{
    private nint module, device;
    private bool initialized;
    private long retry, nextFan, nextVram;
    private int failures;
    private double fan=double.NaN, rpm=double.NaN, memoryTemp=double.NaN;
    private ulong cachedReasons=ulong.MaxValue;
    private string description="";

    [StructLayout(LayoutKind.Sequential)] private struct Memory {public ulong Total, Free, Used;}
    [StructLayout(LayoutKind.Sequential)] private struct Utilization {public uint Load,Memory;}
    [StructLayout(LayoutKind.Sequential)] private struct FanInfo {public uint Version, Index, Speed;}
    [StructLayout(LayoutKind.Sequential)]
    private struct FieldValue
    {
        public uint Id, Scope;
        public long Timestamp, Latency;
        public int Type, Result;
        public ulong Bits;
    }

    private delegate* unmanaged[Cdecl]<int> shutdown;
    private delegate* unmanaged[Cdecl]<nint,uint,uint*,int> temperature, clock;
    private delegate* unmanaged[Cdecl]<nint,uint*,int> power, speed;
    private delegate* unmanaged[Cdecl]<nint,uint*,uint*,int> encoder, decoder;
    private delegate* unmanaged[Cdecl]<nint,ulong*,int> reasons;
    private delegate* unmanaged[Cdecl]<nint,Memory*,int> memory;
    private delegate* unmanaged[Cdecl]<nint,Utilization*,int> utilization;
    private delegate* unmanaged[Cdecl]<nint,FanInfo*,int> fanRpm;
    private delegate* unmanaged[Cdecl]<nint,int,FieldValue*,int> fields;

    private void* Symbol(string name) => NativeLibrary.TryGetExport(module,name,out nint ptr) ? (void*)ptr : null;

    private bool Start()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory,"nvml.dll"),out module)) return false;
        var init=(delegate* unmanaged[Cdecl]<int>)Symbol("nvmlInit_v2");
        var select=(delegate* unmanaged[Cdecl]<uint,nint*,int>)Symbol("nvmlDeviceGetHandleByIndex_v2");
        shutdown=(delegate* unmanaged[Cdecl]<int>)Symbol("nvmlShutdown");
        temperature=(delegate* unmanaged[Cdecl]<nint,uint,uint*,int>)Symbol("nvmlDeviceGetTemperature");
        if(init==null || shutdown==null || select==null || temperature==null || init()!=0) return false;
        initialized=true;
        nint gpu=0;
        if(select(0,&gpu)!=0 || gpu==0) return false;
        device=gpu;
        clock=(delegate* unmanaged[Cdecl]<nint,uint,uint*,int>)Symbol("nvmlDeviceGetClockInfo");
        power=(delegate* unmanaged[Cdecl]<nint,uint*,int>)Symbol("nvmlDeviceGetPowerUsage");
        speed=(delegate* unmanaged[Cdecl]<nint,uint*,int>)Symbol("nvmlDeviceGetFanSpeed");
        fanRpm=(delegate* unmanaged[Cdecl]<nint,FanInfo*,int>)Symbol("nvmlDeviceGetFanSpeedRPM");
        utilization=(delegate* unmanaged[Cdecl]<nint,Utilization*,int>)Symbol("nvmlDeviceGetUtilizationRates");
        encoder=(delegate* unmanaged[Cdecl]<nint,uint*,uint*,int>)Symbol("nvmlDeviceGetEncoderUtilization");
        decoder=(delegate* unmanaged[Cdecl]<nint,uint*,uint*,int>)Symbol("nvmlDeviceGetDecoderUtilization");
        memory=(delegate* unmanaged[Cdecl]<nint,Memory*,int>)Symbol("nvmlDeviceGetMemoryInfo");
        reasons=(delegate* unmanaged[Cdecl]<nint,ulong*,int>)Symbol("nvmlDeviceGetCurrentClocksEventReasons");
        if(reasons==null) reasons=(delegate* unmanaged[Cdecl]<nint,ulong*,int>)Symbol("nvmlDeviceGetCurrentClocksThrottleReasons");
        fields=(delegate* unmanaged[Cdecl]<nint,int,FieldValue*,int>)Symbol("nvmlDeviceGetFieldValues");
        nextFan=nextVram=0;
        return true;
    }

    private void Failed(long now)
    {
        Dispose();
        retry=now+SensorUtil.Backoff(failures++);
    }

    private static readonly string[] names=
    {
        "空闲","应用时钟","软件功率上限","硬件限频","同步加速","软件温控","硬件温控","外部功率制动",
        "显示时钟","板卡限制","可靠性策略"
    };

    internal static string Describe(ulong flags)
    {
        if(flags==0) return "未触发";
        string result="";
        for(int i=0;i<=names.Length;i++)
        {
            if ((i==names.Length ? flags>>i : ((flags>>i)&1))==0) continue;
            string label=i==names.Length?"其他限制":names[i];
            result=result.Length==0?label:result+" / "+label;
        }
        return result;
    }

    private double ReadMemoryTemp()
    {
        if(fields==null) return double.NaN;
        var f=new FieldValue{Id=82}; // NVML_FI_DEV_MEMORY_TEMP
        if(fields(device,1,&f)!=0 || f.Result!=0) return double.NaN;
        double t=f.Type switch
        {
            0=>BitConverter.UInt64BitsToDouble(f.Bits),
            1 or 2=>(uint)f.Bits,
            3=>f.Bits,
            4=>(long)f.Bits,
            _=>double.NaN
        };
        return t is >0 and <=150 ? t : double.NaN;
    }

    public GpuReading Read(long now, bool gaming)
    {
        var value=new GpuReading();
        if(device==0)
        {
            if (now<retry) return value;
            if (!Start()) {Failed(now);return value;}
        }
        uint n=0, time=0;
        int result=temperature(device,0,&n);
        if(result!=0 || n>150) {Failed(now);return value;}
        failures=0;
        value.Temperature=n;
        Utilization u=default;
        if (utilization!=null && utilization(device,&u)==0 && u.Load<=100) value.Load=u.Load;
        Memory mem=default;
        if(memory!=null && memory(device,&mem)==0 && mem.Total>0 && mem.Used<=mem.Total && mem.Total<1UL<<50)
        {
            value.Used=mem.Used/1073741824.0;
            value.Total=mem.Total/1073741824.0;
        }
        if (power!=null && power(device,&n)==0 && n<=2000000) value.Power=n/1000.0;
        if (clock!=null)
        {
            if(clock(device,0,&n)==0 && n<=10000) value.Clock=n;
            if(clock(device,2,&n)==0 && n<=50000) value.MemoryClock=n;
        }
        if(encoder!=null && encoder(device,&n,&time)==0 && n<=100) value.Encoder=n;
        if(decoder!=null && decoder(device,&n,&time)==0 && n<=100) value.Decoder=n;
        ulong flags=0;
        if(reasons!=null && reasons(device,&flags)==0)
        {
            value.Reasons=flags;
            if(flags!=cachedReasons || description.Length==0) {cachedReasons=flags;description=Describe(flags);}
            value.Limits=description;
        }
        // Fan polling costs more than all clock/usage queries combined on this driver.
        if(now>=nextFan)
        {
            nextFan=now+(gaming?4500:2800);
            fan=(speed!=null && speed(device,&n)==0 && n<=200)?n:double.NaN;
            var info=new FanInfo{Version=(1u<<24)|(uint)sizeof(FanInfo),Index=0};
            rpm=(fanRpm!=null && fanRpm(device,&info)==0 && info.Speed<=30000)?info.Speed:double.NaN;
        }
        if(now>=nextVram)
        {
            memoryTemp=ReadMemoryTemp();
            nextVram=now+(double.IsFinite(memoryTemp)?2500:60000);
        }
        value.Fan=fan;value.Rpm=rpm;value.MemoryTemp=memoryTemp;
        return value;
    }

    public void Dispose()
    {
        if(initialized && shutdown!=null) shutdown();
        initialized=false;
        if(module!=0) NativeLibrary.Free(module);
        module=device=0;
    }
}
