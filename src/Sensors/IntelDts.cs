#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Threading;

namespace Pulse;

// One socket, Intel Raptor Lake-S.  Read the package, not the current core.
// Intel 743844 §4.1.3.2 and SDM Vol.3B "Package Thermal Management".
// The on-die readout is relative to TjMax, irrespective of TCC offset.
// The current thermal signal is bit 0. A sticky event log is not a live trip.
internal static class IntelDts
{
    internal const string Source = "Intel DTS · PawnIO";
    internal const string Absent = "未检测到兼容的 PawnIO 驱动";
    internal const string Denied = "读取 CPU 封装需要后台监控权限";
    internal const string Incompatible = "当前处理器不支持本机直读";
    internal const string Stale = "CPU 封装温度未更新";
    internal const string Waiting = "正在读取 CPU 封装温度";
    internal const string Unavailable = "CPU 封装温度暂不可用";

    internal readonly record struct Reading(long Utc, long Tick, int Celsius, bool Hot, string? Info)
    {
        internal static Reading Failure(string reason) => new(0,0,0,false,reason);
        internal bool Valid(long now,long utc) => Info == null && Tick >= 0 && now - Tick is >= 0 and <= 2500 &&
            Celsius is >= 1 and <= 125 && Sample.ValidStamp(Utc,utc,2500);

        internal void Publish(Sample s,long now,long utc)
        {
            if (Valid(now,utc))
            {
                s.CpuTemp=Celsius;
                s.Throttled=Hot;
                s.CpuStamp=Utc;
                s.CpuSource=Source;
                return;
            }
            // A separate valid export may still be available. Do not splice a
            // stale temperature from one reader onto another reader's flags.
            if (s.CpuSource is "HWiNFO · DTS" or "HWiNFO SM2 · DTS" &&
                s.CpuTemp is >= 1 and <= 125 && Sample.ValidStamp(s.CpuStamp,utc,4000)) return;
            s.CpuStamp=0;
            s.Throttled=false;
            if (s.CpuSource=="HWiNFO · 温控未核验" && s.CpuTemp is >= 1 and <= 125) return;
            s.CpuTemp=double.NaN;
            s.CpuSource=Info ?? (Utc==0 ? Waiting : Stale);
        }
    }

    internal static bool Decode(ulong target,ulong status,long utc,long tick,out Reading r)
    {
        r=Reading.Failure(Unavailable);
        int tjMax=(int)(target>>16 & 255);
        int distance=(int)(status>>16 & 127);
        int temperature=tjMax-distance;
        // On supported desktop parts require the observed valid-read flag.
        // All-zero or all-one driver responses must not look like overheat.
        if (utc<=0 || tick<0 || tjMax is < 70 or > 115 || status is 0 or uint.MaxValue or ulong.MaxValue ||
            (status & 0x80000000UL)==0 || temperature is < 1 or > 115) return false;
        r=new(utc,tick,temperature,(status&1)!=0,null);
        return true;
    }

    internal static bool Supports(int signature,int featureFlags) =>
        ((signature>>8)&15)==6 && (((signature>>12)&0xf0)|((signature>>4)&15)) is 0xb7 or 0xbf &&
        (featureFlags & 0x41)==0x41; // CPUID.6:EAX.DTS and package thermal management

    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern unsafe int GetLogicalProcessorInformationEx(int relationship,byte* data,uint* bytes);
    internal static unsafe bool Host()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64 || !X86Base.IsSupported)
            return false;
        var id=X86Base.CpuId(0,0);
        if (id.Eax<6 || id.Ebx!=0x756e6547 || id.Edx!=0x49656e69 || id.Ecx!=0x6c65746e ||
            !Supports(X86Base.CpuId(1,0).Eax,X86Base.CpuId(6,0).Eax)) return false;
        uint bytes=4096;
        byte* data=stackalloc byte[4096];
        return GetLogicalProcessorInformationEx(3,data,&bytes)!=0 && bytes is >= 32 and <=4096 &&
            *(uint*)data==3 && *(uint*)(data+4)==bytes;
    }
}

// Only the unmodified, read-only IntelMSR module from the official 0.2.3
// release. No install or driver management, never accepts an address, file,
// command, register or module from the user interface or external input.
internal sealed unsafe class IntelPackageReader : IDisposable
{
    private const string LibraryHash="D71F62627D66983BB9F5B1C269F27BCD8C1B8A46E794377A6330F84C198F4443";
    private const string ModuleHash="ED41A0D0DE082F4668A9CACCB9681EBBAD97A8ED3452C41918DDA1EB454B77A9";
    private const string Unsupported="PawnIO 版本尚未核验";
    private const string ModuleError="CPU 只读模块未能加载";
    private const string BadTarget="未能确认 CPU 温度基准";
    private const string BadTemperature="未获得有效的 CPU 封装温度";
    private const string NoDriver="PawnIO 驱动当前不可用";

    private nint lib,device;
    private delegate* unmanaged[Stdcall]<nint,byte*,ulong*,nuint,ulong*,nuint,nuint*,int> read;
    private delegate* unmanaged[Stdcall]<nint,int> close;

    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern nint LoadLibraryExW(string path,nint reserved,uint flags);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern int FreeLibrary(nint library);

    internal static bool Resource(Span<byte> bytes)
    {
        using var stream=typeof(IntelPackageReader).Assembly.GetManifestResourceStream("Pulse.IntelDts");
        if (stream==null || stream.Length!=4068 || bytes.Length!=4068) return false;
        stream.ReadExactly(bytes);
        return Convert.ToHexString(SHA256.HashData(bytes))==ModuleHash;
    }

    private string? Open()
    {
        if (!IntelDts.Host()) return IntelDts.Incompatible;
        string root=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)) return IntelDts.Absent;
        string path=Path.Combine(root,"PawnIO","PawnIOLib.dll");
        if (!File.Exists(path)) return IntelDts.Absent;
        // The DLL is part of the existing installation. Reject unknown builds,
        // path redirects and unverified side-by-side copies in the app folder.
        if ((File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) return Unsupported;
        using var dll=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (dll.Length!=39248 || Convert.ToHexString(SHA256.HashData(dll))!=LibraryHash) return Unsupported;
        Span<byte> module=stackalloc byte[4068];
        if (!Resource(module)) return ModuleError;
        lib=LoadLibraryExW(path,0,0x800); // absolute DLL path, system32 dependencies only
        if (lib==0) return Unsupported;
        var version=(delegate* unmanaged[Stdcall]<uint*,int>)NativeLibrary.GetExport(lib,"pawnio_version");
        var open=(delegate* unmanaged[Stdcall]<nint*,int>)NativeLibrary.GetExport(lib,"pawnio_open");
        var load=(delegate* unmanaged[Stdcall]<nint,byte*,nuint,int>)NativeLibrary.GetExport(lib,"pawnio_load");
        close=(delegate* unmanaged[Stdcall]<nint,int>)NativeLibrary.GetExport(lib,"pawnio_close");
        read=(delegate* unmanaged[Stdcall]<nint,byte*,ulong*,nuint,ulong*,nuint,nuint*,int>)NativeLibrary.GetExport(lib,"pawnio_execute");
        uint api=0;
        if (version(&api)!=0 || api>>16!=2) return Unsupported;
        nint handle=0;
        int hr=open(&handle);
        if (hr!=0 || handle is 0 or -1) return hr==unchecked((int)0x80070005) ? IntelDts.Denied : NoDriver;
        device=handle;
        fixed(byte* blob=module)
            if (load(device,blob,(nuint)module.Length)!=0) return ModuleError;
        return null;
    }

    internal string? EnsureOpen()=>device==0 ? Open() : null;

    internal IntelDts.Reading Temperature()
    {
        // Capture the thermal reference and current state before the
        // independent energy queries. Never mix their freshness or flags.
        long tick=Environment.TickCount64;
        long utc=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ulong temperatureTarget=0x1a2, packageStatus=0x1b1, tj=0, status=0;
        nuint count=0;
        fixed(byte* fn="ioctl_read_msr\0"u8)
        {
            if (read(device,fn,&temperatureTarget,1,&tj,1,&count)!=0 || count!=1) return IntelDts.Reading.Failure(BadTarget);
            count=0;
            if (read(device,fn,&packageStatus,1,&status,1,&count)!=0 || count!=1) return IntelDts.Reading.Failure(BadTemperature);
        }
        if (Environment.TickCount64-tick is <0 or >250) return IntelDts.Reading.Failure(IntelDts.Stale);
        return IntelDts.Decode(tj,status,utc,tick,out var r) ? r : IntelDts.Reading.Failure(BadTemperature);
    }

    private IntelRapl counter;

    internal IntelRapl.Reading Power()
    {
        ulong powerUnit=0x606, packageEnergy=0x611, units=0, energy=0;
        nuint count=0;
        long start=Stopwatch.GetTimestamp(),before,after;
        fixed(byte* fn="ioctl_read_msr\0"u8)
        {
            if(read(device,fn,&powerUnit,1,&units,1,&count)!=0 || count!=1)
                return counter.Reset(IntelRapl.BadUnit);
            count=0;
            before=Stopwatch.GetTimestamp();
            if(read(device,fn,&packageEnergy,1,&energy,1,&count)!=0 || count!=1)
                return counter.Reset(IntelRapl.BadCounter);
            after=Stopwatch.GetTimestamp();
        }
        long tick=Environment.TickCount64;
        long utc=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if(after<before || after-before>Stopwatch.Frequency/40 || after-start>Stopwatch.Frequency/10)
            return counter.Reset(IntelRapl.Delayed);
        return counter.Observe(units,energy,utc,tick,before+(after-before)/2);
    }

    public void Dispose()
    {
        counter=default;
        if (device!=0) {close(device);device=0;}
        if (lib!=0) {FreeLibrary(lib);lib=0;}
        read=null;
        close=null;
    }
}

// Dedicated background thread. Prefetch requests are coalesced, no hardware
// work, waiting or allocation on the fast frame / HUD path.
internal sealed class IntelPackageWorker : IDisposable
{
    private readonly AutoResetEvent next=new(false);
    private readonly object gate=new();
    private readonly Thread thread;
    private volatile bool exit;
    private IntelDts.Reading latest;
    private IntelRapl.Reading power;
    private long previous=-1;

    internal IntelPackageWorker()
    {
        thread=new Thread(Loop){Name="Pulse · CPU package",IsBackground=true,Priority=ThreadPriority.BelowNormal};
        thread.Start();
    }

    internal void Request()
    {
        long t=Environment.TickCount64;
        if (exit || previous>=0 && t-previous is >=0 and <500) return;
        previous=t;
        next.Set();
    }

    internal void Copy(Sample s,long tick)
    {
        IntelDts.Reading temperature;
        IntelRapl.Reading energy;
        lock(gate){temperature=latest;energy=power;}
        long utc=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        temperature.Publish(s,tick,utc);
        energy.Publish(s,tick,utc);
    }

    private void Loop()
    {
        using var reader=new IntelPackageReader();
        long retry=0,temperatureRetry=0,powerRetry=0;
        while(!exit)
        {
            next.WaitOne();
            if(exit) break;
            long now=Environment.TickCount64;
            if(now<retry) continue;
            string? failure;
            try
            {
                failure=reader.EnsureOpen();
                if(failure==null)
                {
                    // A missing RAPL register must never discard a valid DTS
                    // measurement or throttle temperature polling, or vice versa.
                    if(now>=temperatureRetry)
                    {
                        var temp=reader.Temperature();
                        lock(gate) latest=temp;
                        temperatureRetry=temp.Info==null ? 0 : now+15000;
                    }
                    if(now>=powerRetry)
                    {
                        var watts=reader.Power();
                        lock(gate) power=watts;
                        powerRetry=watts.Info is IntelRapl.BadUnit or IntelRapl.BadCounter or IntelRapl.Delayed ? now+15000 : 0;
                    }
                    if(temperatureRetry>0 && powerRetry>0)
                    {
                        reader.Dispose();
                        retry=Math.Min(temperatureRetry,powerRetry);
                        temperatureRetry=powerRetry=0;
                    }
                    continue;
                }
            }
            catch(Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or
                DllNotFoundException or EntryPointNotFoundException or System.Security.SecurityException or InvalidOperationException or
                ArgumentException or CryptographicException or NotSupportedException)
            {
                failure="CPU 封装传感器暂不可用";
            }
            reader.Dispose();
            lock(gate)
            {
                latest=IntelDts.Reading.Failure(failure);
                power=IntelRapl.Reading.Failure(failure);
            }
            temperatureRetry=powerRetry=0;
            retry=Environment.TickCount64+(failure is IntelDts.Incompatible or IntelDts.Denied ? 300000 : 15000);
        }
    }

    public void Dispose()
    {
        exit=true;
        next.Set();
        if(thread.Join(250)) next.Dispose();
    }
}
