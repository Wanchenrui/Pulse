#nullable enable
using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>Read-only kernel times. EfficiencyClass is ordered by performance, not by efficiency.</summary>
internal sealed unsafe class CpuCollector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Times
    {
        public long Idle, Kernel, User, Dpc, Interrupt;
        public uint Interrupts;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerInfo
    {
        public uint Number, MaxMHz, CurrentMHz, Limit, MaxIdle, CurrentIdle;
    }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int info, void* buffer, int size, out int used);
    [DllImport("kernel32.dll")] private static extern int GetSystemCpuSetInformation(void* data, int size, out int used, nint process, int flags);
    [DllImport("kernel32.dll")] private static extern int GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int info, void* input, int inBytes, void* output, int outBytes);

    private const int MaxCpus = 64; // Mixed processor groups need a separate query per group.
    private readonly Times[] last = new Times[MaxCpus];
    private readonly byte[] classes = new byte[MaxCpus];
    private readonly uint[] nominal = new uint[MaxCpus];
    private int previousCount, topologyCount;
    private byte lowClass, highClass;
    private long lastTotal, lastIdle;
    private long updateTopology;
    internal ReadOnlySpan<uint> Nominal => nominal;

    public CpuCollector()
    {
        ReadTopology();
        Times* t = stackalloc Times[MaxCpus];
        if (NtQuerySystemInformation(8, t, sizeof(Times)*MaxCpus, out int n) == 0 && n > 0 && n <= sizeof(Times)*MaxCpus)
        {
            previousCount = n / sizeof(Times);
            new ReadOnlySpan<Times>(t, previousCount).CopyTo(last);
        }
        if (GetSystemTimes(out lastIdle, out long k, out long u) != 0) lastTotal = k+u;
    }

    private void ReadTopology()
    {
        updateTopology = Environment.TickCount64 + 60000;
        topologyCount = 0;
        lowClass = byte.MaxValue;
        highClass = byte.MinValue;
        byte* buffer = stackalloc byte[8192];
        if (GetSystemCpuSetInformation(buffer,8192,out int n,0,0)==0 || n>8192) return;
        ulong seen=0;
        int count=0;
        for (int i=0; i<n;)
        {
            byte* entry = buffer+i;
            if (n-i < 8) return;
            int size = *(int*)entry;
            if (size < 8 || size > n-i) return;
            if (*(int*)(entry+4) == 0)
            {
                if (size<20 || *(ushort*)(entry+12)!=0) return;
                byte index = entry[14], cls=entry[18];
                if (index>=MaxCpus || (seen & (1UL<<index))!=0) return;
                classes[index]=cls;
                seen |= 1UL<<index;
                count++;
                lowClass=Math.Min(lowClass,cls);
                highClass=Math.Max(highClass,cls);
            }
            i+=size;
        }
        if (lowClass==highClass || seen != (count==64?ulong.MaxValue:(1UL<<count)-1)) return;
        topologyCount=count;
    }

    private static double Ratio(long numerator, long denominator) =>
        denominator<=0 || numerator<0 ? double.NaN : Math.Clamp(100.0 * numerator / denominator, 0, 100);

    internal void Read(Sample s, long now)
    {
        if (now >= updateTopology) ReadTopology();
        Times* t=stackalloc Times[MaxCpus];
        int result=NtQuerySystemInformation(8,t,sizeof(Times)*MaxCpus,out int n);
        if(result!=0 || n<=0 || n>sizeof(Times)*MaxCpus || n%sizeof(Times)!=0)
        {
            previousCount=0;
            if (GetSystemTimes(out long idle,out long kernel,out long user)!=0)
            {
                long total=kernel+user, dt=total-lastTotal;
                if(lastTotal>0 && idle>=lastIdle) s.Cpu=Ratio(dt-(idle-lastIdle),dt);
                lastTotal=total;
                lastIdle=idle;
            }
            return;
        }
        int count=n/sizeof(Times);
        bool valid=previousCount==count;
        long dtAll=0, idleAll=0, dpc=0, pTotal=0, eTotal=0, pBusy=0, eBusy=0;
        long totalTime=0,idleTime=0;
        for(int i=0;i<count;i++)
        {
            ref Times old=ref last[i];
            long dt=t[i].Kernel-old.Kernel+t[i].User-old.User;
            long di=t[i].Idle-old.Idle, dd=t[i].Dpc-old.Dpc;
            old=t[i];
            if (dt<0 || di<0 || dd<0) valid=false;
            dtAll+=dt;
            idleAll+=di;
            totalTime+=t[i].Kernel+t[i].User;
            idleTime+=t[i].Idle;
            dpc+=dd;
            if(classes[i]==highClass){pTotal+=dt;pBusy+=Math.Max(0,dt-di);}
            if(classes[i]==lowClass){eTotal+=dt;eBusy+=Math.Max(0,dt-di);}
        }
        previousCount=count;
        lastTotal=totalTime;lastIdle=idleTime;
        if(valid)
        {
            s.Cpu=Ratio(dtAll-idleAll,dtAll);
            s.Dpc=Ratio(dpc,dtAll);
            if (topologyCount==count)
            {
                s.PCore=Ratio(pBusy,pTotal);
                s.ECore=Ratio(eBusy,eTotal);
            }
        }

        // Standard fallback only. Windows CurrentMhz is a throttle estimate and may omit boost.
        PowerInfo* p=stackalloc PowerInfo[MaxCpus];
        if (CallNtPowerInformation(11,null,0,p,count*sizeof(PowerInfo))==0)
        {
            uint mhz=0;
            for(int i=0;i<count;i++)
            {
                if(p[i].Number>=count || p[i].MaxMHz is <100 or >15000) continue;
                nominal[p[i].Number]=p[i].MaxMHz;
                if(p[i].CurrentMHz<=15000) mhz=Math.Max(mhz,p[i].CurrentMHz);
            }
            if(mhz!=0) {s.CpuMHz=mhz;s.CpuClockSource="Windows · 节流频率估计";}
        }
    }
}

/// <summary>
/// Read HWiNFO Gadget values without UI automation, shared memory or fixed slot numbers.
/// Do not let a remapped slot or stale key drive a power change. Compare both identity and
/// displayed units on each validated read. Key timestamp, never observer time, identifies samples.
/// </summary>
internal sealed unsafe class HwInfoCollector
{
    private const string Key = @"Software\HWiNFO64\VSB";
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int RegOpenKeyExW(nint root,string path,int options,int access,out nint key);
    [DllImport("advapi32.dll")] private static extern int RegCloseKey(nint key);
    [DllImport("advapi32.dll",ExactSpelling=true)] private static extern int RegQueryInfoKeyW(nint key,nint a,nint b,nint c,nint d,nint e,nint f,out uint total,nint h,nint i,nint j,out long stamp);
    [DllImport("advapi32.dll",ExactSpelling=true)] private static extern int RegEnumValueW(nint key,uint i,char* name,ref uint length,nint reserved,nint type,nint data,nint bytes);
    [DllImport("advapi32.dll",ExactSpelling=true)] private static extern int RegQueryValueExW(nint key,char* name,nint reserved,out uint type,char* value,ref uint bytes);
    [DllImport("advapi32.dll",ExactSpelling=true)] private static extern int RegQueryMultipleValuesW(nint key,ValueEntry* values,int count,byte* data,ref int bytes);
    [StructLayout(LayoutKind.Sequential)]
    private struct ValueEntry {public char* Name;public uint Length;public byte* Value;public uint Type;}
    private const int NameSize=20;
    private readonly char[] names=new char[256*4*NameSize];

    internal enum Kind : byte
    {
        None, CpuTemp, CpuThrottle, CpuPower, CpuFrequency,
        GpuTemp, GpuThrottle, GpuPower, GpuLoad, VramTemp, VramUsed, VramFree, GpuMemoryClock, GpuClock, Fan, Rpm
    }

    private struct Slot { public uint Number; public Kind Kind; }
    private readonly Slot[] known=new Slot[256];
    private int count;
    private long nextScan;
    private uint priorValues;
    private const StringComparison CI = StringComparison.OrdinalIgnoreCase;

    private static int Get(nint key, ReadOnlySpan<char> prefix, uint number, Span<char> text)
    {
        Span<char> name=stackalloc char[32];
        prefix.CopyTo(name);
        if (!number.TryFormat(name[prefix.Length..],out int digits, default, CultureInfo.InvariantCulture)) return 0;
        name[prefix.Length+digits]='\0';
        uint bytes=(uint)(text.Length*2);
        fixed(char* ptr=text, prop=name)
        {
            if (RegQueryValueExW(key,prop,0,out uint type,ptr,ref bytes)!=0 || type!=1 || bytes<2 ||
                (bytes & 1)!=0 || bytes>text.Length*2 || text[(int)(bytes/2)-1]!='\0') return 0;
        }
        var result=text[..((int)(bytes/2)-1)];
        return result.IndexOf('\0')>=0 ? 0 : result.Length;
    }

    internal static Kind Classify(ReadOnlySpan<char> sensor, ReadOnlySpan<char> label)
    {
        sensor=sensor.Trim();
        label=label.Trim();
        if (sensor.StartsWith("CPU [#0]",CI))
        {
            if(sensor.EndsWith(": DTS",CI))
            {
                if(label.SequenceEqual("CPU 封装") || label.Equals("CPU Package",CI)) return Kind.CpuTemp;
                if(label.SequenceEqual("封装/环形总线过热降频") || label.Equals("Package/Ring Thermal Throttling",CI) ||
                   label.Equals("Package Thermal Throttling",CI) || label.SequenceEqual("封装过热降频")) return Kind.CpuThrottle;
            }
            if(label.SequenceEqual("CPU 封装功耗") || label.SequenceEqual("CPU 封装功率") || label.Equals("CPU Package Power",CI))return Kind.CpuPower;
            if(label.StartsWith("Core ",CI) && label.EndsWith(" Clock",CI) ||
               label.StartsWith("核心 ",CI) && (label.EndsWith("时钟") || label.EndsWith("频率")) ||
               label.Equals("Maximum Core Clock",CI) || label.SequenceEqual("最高核心频率")) return Kind.CpuFrequency;
            return Kind.None;
        }
        if(!(sensor.StartsWith("dGPU [#0]",CI)||sensor.StartsWith("GPU [#0]",CI)) || !sensor.Contains("NVIDIA",CI)) return Kind.None;
        if(label.SequenceEqual("GPU 温度") || label.Equals("GPU Temperature",CI)) return Kind.GpuTemp;
        if(label.SequenceEqual("性能受限 - 过热") || label.Equals("Performance Limit - Thermal",CI)) return Kind.GpuThrottle;
        if(label.SequenceEqual("GPU 功率") || label.Equals("GPU Power",CI)) return Kind.GpuPower;
        if(label.SequenceEqual("GPU 核心使用率") || label.Equals("GPU Core Load",CI)) return Kind.GpuLoad;
        if(label.SequenceEqual("显存结温") || label.Equals("GPU Memory Junction Temperature",CI)) return Kind.VramTemp;
        if(label.SequenceEqual("分配显存") || label.Equals("GPU Memory Allocated",CI)) return Kind.VramUsed;
        if(label.SequenceEqual("可用显存") || label.Equals("GPU Memory Available",CI)) return Kind.VramFree;
        if(label.SequenceEqual("显存频率") || label.Equals("GPU Memory Clock",CI)) return Kind.GpuMemoryClock;
        if(label.SequenceEqual("GPU 时钟") || label.Equals("GPU Clock",CI)) return Kind.GpuClock;
        if(label.Equals("GPU Fan",CI) || label.SequenceEqual("GPU 风扇")) return Kind.Fan;
        return Kind.None;
    }

    private void Discover(nint key, uint entries, long now)
    {
        count=0;
        Span<char> sensor=stackalloc char[320], label=stackalloc char[128];
        char* name=stackalloc char[128];
        for(uint i=0;i<Math.Min(entries,4096) && count<known.Length;i++)
        {
            uint chars=128;
            if (RegEnumValueW(key,i,name,ref chars,0,0,0,0)!=0 || chars<6 || chars>=128) continue;
            var prop=new ReadOnlySpan<char>(name,(int)chars);
            if(!prop.StartsWith("Label",CI) || !uint.TryParse(prop[5..],NumberStyles.None,CultureInfo.InvariantCulture,out uint number)) continue;
            Kind kind=Classify(sensor[..Get(key,"Sensor",number,sensor)],label[..Get(key,"Label",number,label)]);
            if(kind!=Kind.None)
            {
                for(int k=0;k<4;k++)
                {
                    string prefix=k switch{0=>"Sensor",1=>"Label",2=>"ValueRaw",_=>"Value"};
                    Span<char> storage=names.AsSpan((count*4+k)*NameSize,NameSize);
                    prefix.CopyTo(storage);
                    number.TryFormat(storage[prefix.Length..],out int digits,default,CultureInfo.InvariantCulture);
                    storage[prefix.Length+digits]='\0';
                }
                known[count++]=new Slot{Number=number,Kind=kind};
            }
        }
        priorValues=entries;
        nextScan=now+(count>0?30000:3000);
    }

    private static bool MatchesUnit(Kind kind,ReadOnlySpan<char> value)
    {
        return kind switch
        {
            Kind.CpuTemp or Kind.GpuTemp or Kind.VramTemp => value.EndsWith("℃") || value.EndsWith("°C",CI) || value.EndsWith("° C",CI),
            Kind.CpuPower or Kind.GpuPower => value.EndsWith(" W",CI),
            Kind.CpuFrequency or Kind.GpuClock or Kind.GpuMemoryClock => value.EndsWith(" MHz",CI),
            Kind.GpuLoad or Kind.Fan => value.EndsWith("%"),
            Kind.VramUsed or Kind.VramFree => value.EndsWith(" MB",CI) || value.EndsWith(" MiB",CI),
            Kind.Rpm => value.EndsWith(" RPM",CI),
            _ => false
        };
    }
    private static int Flag(ReadOnlySpan<char> value) =>
        value.SequenceEqual("是") || value.Equals("Yes",CI) || value.SequenceEqual("1") ? 1 :
        value.SequenceEqual("否") || value.Equals("No",CI) || value.SequenceEqual("0") ? 0 : -1;

    private static ReadOnlySpan<char> BatchValue(ValueEntry* entry,byte* data,int size)
    {
        if(entry->Type!=1 || entry->Length<2 || (entry->Length&1)!=0 || entry->Length>size ||
           entry->Value<data || entry->Value>data+size-entry->Length) return default;
        var value=new ReadOnlySpan<char>((char*)entry->Value,(int)entry->Length/2);
        return value[^1]=='\0' && value[..^1].IndexOf('\0')<0 ? value[..^1] : default;
    }

    public void Read(Sample s, long now)
    {
        if (RegOpenKeyExW(unchecked((int)0x80000001),Key,0,1,out nint key)!=0) {nextScan=0;return;}
        try
        {
            if (RegQueryInfoKeyW(key,0,0,0,0,0,0,out uint entries,0,0,0,out long stamp)!=0) return;
            long age=DateTime.UtcNow.ToFileTimeUtc()-stamp;
            if (age < -10000000 || age>120000000) return;
            if(now>=nextScan || priorValues!=entries) Discover(key,entries,now);
            if (count==0) return;
            // A single atomic Registry read keeps labels, units and values together even
            // during a Gadget reconfiguration. Fall back per slot for partial exports.
            ValueEntry* vals=stackalloc ValueEntry[count*4];
            int capacity=Math.Clamp(count*512,4096,32768), bytes=capacity;
            byte* data=stackalloc byte[capacity];
            bool batch;
            fixed(char* first=names)
            {
                for(int k=0;k<count*4;k++) vals[k]=new ValueEntry{Name=first+k*NameSize};
                batch=RegQueryMultipleValuesW(key,vals,count*4,data,ref bytes)==0 && bytes>=0 && bytes<=capacity;
            }
            Span<char> sensor=stackalloc char[320], label=stackalloc char[128], raw=stackalloc char[96], shown=stackalloc char[96];
            Span<char> heatOrigin=stackalloc char[320];
            int heatLength=0, tempCount=0, flagCount=0, throttle=-1;
            bool same=true;
            double free=double.NaN, highest=double.NaN, packagePower=double.NaN;
            for(int i=0;i<count;i++)
            {
                uint n=known[i].Number;
                ValueEntry* slot=vals+4*i;
                ReadOnlySpan<char> source=batch?BatchValue(slot,data,bytes):sensor[..Get(key,"Sensor",n,sensor)];
                Kind kind=Classify(source,batch?BatchValue(slot+1,data,bytes):label[..Get(key,"Label",n,label)]);
                if(kind!=known[i].Kind) {nextScan=0;continue;}
                ReadOnlySpan<char> value=batch?BatchValue(slot+2,data,bytes).Trim():raw[..Get(key,"ValueRaw",n,raw)].Trim();
                if(kind==Kind.CpuTemp || kind==Kind.CpuThrottle)
                {
                    if(source.Length>heatOrigin.Length){same=false;continue;}
                    if(heatLength==0){source.CopyTo(heatOrigin);heatLength=source.Length;}
                    else same &= MemoryExtensions.Equals(heatOrigin[..heatLength],source,CI);
                    if(kind==Kind.CpuThrottle) {flagCount++;throttle=Flag(value); continue;}
                    tempCount++;
                }
                if(kind==Kind.GpuThrottle)
                {
                    int flag=Flag(value);
                    s.GpuThrottleObserved=flag>=0;
                    s.GpuThrottled=flag==1;
                    continue;
                }
                ReadOnlySpan<char> display=batch?BatchValue(slot+3,data,bytes).Trim():shown[..Get(key,"Value",n,shown)].Trim();
                if(kind==Kind.Fan && display.EndsWith(" RPM",CI)) kind=Kind.Rpm;
                if (!MatchesUnit(kind,display) || !double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double d) || !double.IsFinite(d)) continue;
                switch(kind)
                {
                    case Kind.CpuTemp when d is >=-10 and <=125: s.CpuTemp=d; break;
                    case Kind.CpuPower when d is >=0 and <=1500: packagePower=d;break;
                    case Kind.CpuFrequency when d is >0 and <=15000: if(!(highest>=d)) highest=d;break;
                    case Kind.GpuTemp when d is >=-10 and <=125: s.GpuTemp=d;break;
                    case Kind.GpuPower when d is >=0 and <=2000: s.GpuPower=d;break;
                    case Kind.GpuLoad when d is >=0 and <=100: s.Gpu=d;break;
                    case Kind.VramTemp when d is >=-10 and <=150: s.VramTemp=d;break;
                    case Kind.VramUsed when d is >=0 and <=1048576: s.VramUsed=d/1024;break;
                    case Kind.VramFree when d is >=0 and <=1048576: free=d/1024;break;
                    case Kind.GpuClock when d is >=0 and <=10000: s.GpuMHz=d;break;
                    case Kind.GpuMemoryClock when d is >=0 and <=50000: s.MemMHz=d;break;
                    case Kind.Fan when d is >=0 and <=200: s.Fan=d;break;
                    case Kind.Rpm when d is >=0 and <=30000: s.FanRpm=d;break;
                }
            }
            if (highest>0){s.CpuMHz=highest; s.CpuClockSource="HWiNFO · 已导出核心最高频率";}
            if (s.VramUsed + free>0) s.VramTotal=s.VramUsed+free;
            bool coherent = RegQueryInfoKeyW(key,0,0,0,0,0,0,out _,0,0,0,out long end)==0 && stamp==end;
            long export = stamp/10000-11644473600000L;
            if (coherent && Sample.ValidStamp(export, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 3500))
            {
                if (double.IsFinite(packagePower))
                {
                    s.CpuPower=packagePower;
                    s.CpuPowerStamp=export;
                    s.CpuPowerSource=CpuPowerPoint.Gadget;
                }
                if (double.IsFinite(s.GpuTemp)) {s.GpuSource="HWiNFO Gadget";s.GpuTempStamp=export;}
                if (double.IsFinite(s.GpuPower)) s.GpuPowerStamp=export;
                if (double.IsFinite(s.Gpu)) s.GpuLoadStamp=export;
            }
            else
            {
                s.Gpu = s.GpuPower = s.GpuTemp = s.GpuMHz = s.MemMHz = s.VramTemp = s.VramUsed =
                    s.VramTotal = s.Fan = s.FanRpm = s.CpuPower = double.NaN;
                s.GpuThrottleObserved=s.GpuThrottled=false;
            }
            if(double.IsFinite(s.CpuTemp))
            {
                s.CpuSource="HWiNFO · DTS";
                // A changed stamp means we observed a write in progress. Fail closed and retry next tick.
                if (age<=40000000 && tempCount==1 && flagCount==1 && same && throttle>=0 && coherent)
                {
                    s.CpuStamp=stamp/10000-11644473600000L;
                    s.Throttled=throttle==1;
                }
                else s.CpuSource="HWiNFO · 温控未核验";
            }
        }
        finally {RegCloseKey(key);}
    }
}
