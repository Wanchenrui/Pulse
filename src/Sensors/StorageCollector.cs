#nullable enable
using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Pulse;

internal struct DriveData
{
    internal string Name="", Label="";
    internal int Number=-1;
    internal bool Nvme;
    internal double Temp=double.NaN, Probe2=double.NaN, Probe3=double.NaN;
    internal double Life=double.NaN, Mask=double.NaN;
    internal readonly double Health => double.IsNaN(Mask) ? double.NaN : Mask==0 ? 0 : ((byte)Mask & 0x1c)!=0 ? 2 : 1;
    public DriveData() {}
}

internal struct DiskRates
{
    internal double Read=double.NaN, Write=double.NaN, Queue=double.NaN, Operations=double.NaN, Seconds=double.NaN;
    internal readonly double Latency => Operations>0 ? Seconds*1000 : double.NaN;
    public DiskRates() {}
}

internal struct StorageReading
{
    internal DriveData System=new(), Extra=new();
    internal DiskRates A=new(), B=new();
    internal double PeakMHz=double.NaN;
    internal string Top="";
    internal bool Native;
    internal long SampleQpc;
    public StorageReading() {}

    internal readonly void Publish(Sample s)
    {
        s.DiskSampleQpc=SampleQpc;
        s.DiskCount=System.Number<0 ? 0 : Extra.Number<0 ? 1 : 2;
        s.Disk1Label=System.Label; s.Disk2Label=Extra.Label;
        s.Disk1Nvme=System.Nvme; s.Disk2Nvme=Extra.Nvme;
        s.Disk1Name=System.Name; s.Disk2Name=Extra.Name;
        s.Disk1Temp=System.Temp; s.Disk1Probe2=System.Probe2; s.Disk1Probe3=System.Probe3;
        s.Disk1Life=System.Life; s.Disk1Health=System.Health; s.Disk1Mask=System.Mask;
        s.Disk2Temp=Extra.Temp; s.Disk2Probe2=Extra.Probe2; s.Disk2Probe3=Extra.Probe3;
        s.Disk2Life=Extra.Life; s.Disk2Health=Extra.Health; s.Disk2Mask=Extra.Mask;

        s.Disk1Read=A.Read; s.Disk1Write=A.Write; s.Disk1Queue=A.Queue; s.Disk1Ops=A.Operations; s.Disk1Ms=A.Latency;
        s.Disk2Read=B.Read; s.Disk2Write=B.Write; s.Disk2Queue=B.Queue; s.Disk2Ops=B.Operations; s.Disk2Ms=B.Latency;
        s.DiskSource=s.DiskCount==0 ? "未识别到可独立统计的本地磁盘" :
                    double.IsFinite(System.Mask) || double.IsFinite(Extra.Mask) ? (Native?"Windows 只读 NVMe · PerfLib":"Windows 只读 NVMe · PDH") :
                    double.IsFinite(System.Temp) || double.IsFinite(Extra.Temp) ? (Native?"Windows 温度属性 · PerfLib":"Windows 温度属性 · PDH") :
                    "设备未提供可用的温度或寿命读数";
        if(PeakMHz>0 && !s.CpuClockSource.StartsWith("HWiNFO",StringComparison.Ordinal))
        {
            s.CpuMHz=PeakMHz;
            s.CpuClockSource=Native?"PerfLib · 采样区间各核平均频率的最高估计":"PDH · 采样区间各核平均频率的最高估计";
        }
        s.VramTop=Top;
    }
}

/// <summary>
/// Map local fixed volumes to unique single-disk extents. The system disk, if
/// available, has priority. Do not guess which disk owns a spanned volume.
/// Every handle has desired access 0, and every request is a read-only Windows property query.
/// No protocol command passthrough, firmware IO, storage threshold change or driver installation.
/// </summary>
internal sealed unsafe class StorageCollector : IDisposable
{
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern nint CreateFileW(char* name,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32.dll")] private static extern int DeviceIoControl(nint file,uint ctl,void* src,int length,void* dest,int capacity,out int written,nint overlapped);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern uint GetDriveTypeW(char* root);
    [DllImport("kernel32.dll",ExactSpelling=true)] private static extern uint GetLogicalDrives();
    private const uint QueryProperty=0x002d1400, VolumeExtents=0x00560000;
    private const uint StorageDeviceProperty=0, DeviceTemperature=52, DeviceProtocol=50;
    private readonly PerfCollector counters=new();
    private readonly NativeCounters native=new();
    private long nextDrive, nextMap;
    private uint driveMask;
    private DriveData system=new(), extra=new();

    private static int Map(char letter)
    {
        char* root=stackalloc char[]{letter,':','\\','\0'};
        if(GetDriveTypeW(root)!=3) return -1;
        char* path=stackalloc char[]{'\\','\\','.','\\',letter,':','\0'};
        nint file=CreateFileW(path,0,3,0,3,0,0);
        if(file==-1) return -1;
        try
        {
            uint* extents=stackalloc uint[8];
            return DeviceIoControl(file,VolumeExtents,null,0,extents,32,out int bytes,0)!=0 && bytes==32 &&
                extents[0]==1 && extents[2]<4096 ? (int)extents[2] : -1;
        }
        finally {SensorUtil.CloseHandle(file);}
    }

    // Slots preserve their existing telemetry IDs. Group all letters belonging
    // to the same disk, then select at most two distinct physical device IDs.
    internal static (int first, int second) SelectDisks(ReadOnlySpan<int> numbers, int systemIndex)
    {
        int first=(uint)systemIndex<numbers.Length ? numbers[systemIndex] : -1;
        if(first is <0 or >=4096)
        {
            first=-1;
            foreach(int id in numbers)
                if(id is >=0 and <4096 && (first<0 || id<first)) first=id;
        }
        int second=-1;
        foreach(int id in numbers)
            if(id is >=0 and <4096 && id!=first && (second<0 || id<second)) second=id;
        return (first,second);
    }

    internal static string Letters(ReadOnlySpan<int> numbers,int id)
    {
        if(id<0) return "";
        Span<char> label=stackalloc char[51];
        int n=0;
        for(int i=0;i<Math.Min(26,numbers.Length);i++)
        {
            if(numbers[i]!=id) continue;
            if(n!=0) label[n++]='/';
            label[n++]=(char)('A'+i);
        }
        return new string(label[..n]);
    }

    private void RefreshMap(long now)
    {
        uint mask=GetLogicalDrives();
        if(mask==driveMask && now<nextMap) return;
        Span<int> numbers=stackalloc int[26];
        numbers.Fill(-1);
        for(int i=0;i<26;i++)
            if((mask&(1u<<i))!=0) numbers[i]=Map((char)('A'+i));

        string path=Environment.SystemDirectory;
        int index=path.Length>=2 && path[1]==':' ? char.ToUpperInvariant(path[0])-'A' : -1;
        var (first,second)=SelectDisks(numbers,index);
        system.Number=first; system.Label=Letters(numbers,first);
        extra.Number=second; extra.Label=Letters(numbers,second);
        driveMask=mask;
        // Recheck periodically even if a drive letter was reused by a replacement.
        nextMap=now+(first<0 ? 7500 : 60000);
    }

    private static int Query(nint file,uint property,Span<byte> output)
    {
        output.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(output,property);
        int input=12;
        if(property==DeviceProtocol)
        {
            // STORAGE_PROTOCOL_SPECIFIC_DATA at offset 8. Read 512 bytes of NVMe SMART/Health log (page 2).
            output[8]=3; output[12]=2; output[16]=2;
            output[24]=40; output[29]=2;
            input=560;
        }
        fixed(byte* data=output)
        {
            return DeviceIoControl(file,QueryProperty,data,input,data,output.Length,out int n,0)!=0 && n>=8 && n<=output.Length ? n : 0;
        }
    }

    private static uint U32(ReadOnlySpan<byte> b,int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
    private static int U16(ReadOnlySpan<byte> b,int offset) => BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
    private static ReadOnlySpan<byte> Field(ReadOnlySpan<byte> b,int offset)
    {
        uint start=U32(b,offset);
        if(start<36 || start>=b.Length) return default;
        var a=b[(int)start..];
        int n=a.IndexOf((byte)0);
        if(n<0 || n>128) return default;
        return a[..n].Trim((byte)32);
    }

    internal static bool ParseTemperature(ReadOnlySpan<byte> b,ref DriveData d)
    {
        if(b.Length<40 || U32(b,0)<40 || U32(b,4)>b.Length) return false;
        int size=(int)U32(b,4), count=U16(b,12);
        if(count<1 || size<24+16*count) return false;
        for(int j=0;j<count;j++)
        {
            int at=24+16*j;
            int index=U16(b,at), degrees=(short)U16(b,at+2);
            if(degrees is <-40 or >160) continue;
            if(index==0) d.Temp=degrees;
            if(index==1) d.Probe2=degrees;
            if(index==2) d.Probe3=degrees;
        }
        return double.IsFinite(d.Temp);
    }

    internal static bool ParseHealth(ReadOnlySpan<byte> b,ref DriveData d)
    {
        if(b.Length<560 || U32(b,0)!=48 || U32(b,4)!=48 || U32(b,8)!=3 || U32(b,12)!=2 || U32(b,16)!=2) return false;
        uint offset=U32(b,24), size=U32(b,28);
        if(offset<40 || offset>b.Length-520 || size<512 || size>b.Length-8-offset) return false;
        var log=b.Slice(8+(int)offset,512);
        // A few RAID drivers report success with an empty or 0xff-filled buffer. Do not turn those into healthy disks.
        if(log[3]>100 || log[4]>100 || (log[3]==0 && log[4]==0 && U16(log,1)==0)) return false;
        int temp=U16(log,1)-273, a=U16(log,200)-273, c=U16(log,202)-273;
        if(!double.IsFinite(d.Temp) && temp is >=-40 and <=160) d.Temp=temp;
        if(a is >=-40 and <=160) d.Probe2=a;
        if(c is >=-40 and <=160) d.Probe3=c;
        d.Mask=log[0];
        d.Life=Math.Max(0,100-log[5]);
        return true;
    }

    private static DriveData Inspect(int number,string prefix,string oldName)
    {
        var info=new DriveData{Number=number,Label=prefix,Name=prefix};
        if (number<0) return info;
        Span<char> path=stackalloc char[48];
        const string head=@"\\.\PhysicalDrive";
        head.CopyTo(path);
        if(!number.TryFormat(path[head.Length..],out int len,default,CultureInfo.InvariantCulture)) return info;
        path[head.Length+len]='\0';
        nint file;
        fixed(char* name=path) file=CreateFileW(name,0,3,0,3,0,0);
        if(file==-1) return info;
        try
        {
            Span<byte> bytes=stackalloc byte[4096];
            int n=Query(file,StorageDeviceProperty,bytes);
            if(n<36 || U32(bytes,4)>n || U32(bytes,4)<36 || bytes[10]!=0) return info;
            int length=(int)U32(bytes,4);
            uint bus=U32(bytes,28);
            var model=Field(bytes[..length],16);
            bool nvme=bus==17 || (bus==8 && Field(bytes[..length],12).SequenceEqual("NVMe"u8));
            info.Nvme=nvme;
            if(model.Length>0)
            {
                // 26 letters plus separators, a space and up to 128 model bytes.
                Span<char> text=stackalloc char[192];
                prefix.CopyTo(text);
                text[prefix.Length]=' ';
                int end=prefix.Length+1+Encoding.ASCII.GetChars(model,text[(prefix.Length+1)..]);
                info.Name=text[..end].SequenceEqual(oldName) ? oldName : SensorUtil.Short(text[..end],60);
            }
            // Avoid waking spinning or external storage just for telemetry.
            if(!nvme) return info;
            n=Query(file,DeviceTemperature,bytes);
            ParseTemperature(bytes[..n],ref info);
            n=Query(file,DeviceProtocol,bytes);
            ParseHealth(bytes[..n],ref info);
        }
        finally {SensorUtil.CloseHandle(file);}
        return info;
    }

    public StorageReading Read(long now,bool gaming,bool idle,ReadOnlySpan<uint> nominal,bool includeTop=false)
    {
        if(now>=nextDrive)
        {
            nextDrive=now+(idle?14000:7600);
            RefreshMap(now);
            system=Inspect(system.Number,system.Label,system.Name);
            extra=Inspect(extra.Number,extra.Label,extra.Name);
        }
        var result=new StorageReading{System=system,Extra=extra};
        if(idle) {counters.Suspend();native.Suspend();}
        else
        {
            if(!native.Read(ref result,nominal,now,gaming,includeTop))
            {
                // A partially parsed performance block must not certify quiet disks.
                result=new StorageReading{System=system,Extra=extra};
                if(native.Unavailable)counters.Read(ref result,nominal,now,gaming);
            }
            if(double.IsFinite(result.A.Operations)||double.IsFinite(result.B.Operations))
                result.SampleQpc=System.Diagnostics.Stopwatch.GetTimestamp();
        }
        return result;
    }
    public void Dispose() {native.Dispose();counters.Dispose();}
}

/// <summary>Use English PDH wildcard paths and match the returned physical index. The Win32 formatted array lives on the stack.</summary>
internal sealed unsafe class PerfCollector : IDisposable
{
    [DllImport("pdh.dll",ExactSpelling=true)] private static extern uint PdhOpenQueryW(nint source,nuint id,out nint query);
    [DllImport("pdh.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern uint PdhAddEnglishCounterW(nint query,string path,nuint id,out nint handle);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh.dll",ExactSpelling=true)] private static extern uint PdhGetFormattedCounterArrayW(nint counter,int format,ref int size,out int count,void* result);
    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public char* Name; public uint Status; public double Number; }
    private static readonly string[] Paths=
    {
        @"\PhysicalDisk(*)\Disk Read Bytes/sec", @"\PhysicalDisk(*)\Disk Write Bytes/sec", @"\PhysicalDisk(*)\Current Disk Queue Length",
        @"\PhysicalDisk(*)\Disk Transfers/sec", @"\PhysicalDisk(*)\Avg. Disk sec/Transfer",
        @"\Processor Information(*)\% Processor Performance", @"\GPU Process Memory(*)\Dedicated Usage"
    };
    private readonly nint[] handles=new nint[Paths.Length];
    private nint query;
    private int misses;
    private long nextTry, nextTop;
    private string top="";
    private uint topId;
    private double topAmount;

    private void Open(long now)
    {
        nextTry=now+30000;
        if(PdhOpenQueryW(0,0,out nint handle)!=0) return;
        query=handle;
        for(int i=0;i<Math.Min(handles.Length,6);i++) if(PdhAddEnglishCounterW(query,Paths[i],0,out handles[i])!=0) handles[i]=0;
    }

    private static void Assign(ref DiskRates disk,int counter,double n)
    {
        switch(counter)
        {
            case 0: disk.Read=n/1048576;break;
            case 1: disk.Write=n/1048576;break;
            case 2: disk.Queue=n;break;
            case 3: disk.Operations=n;break;
            case 4: disk.Seconds=n;break;
        }
    }

    private static ReadOnlySpan<char> Name(byte* buffer,int size,char* name)
    {
        if ((byte*)name<buffer || (byte*)name>=buffer+size) return default;
        var text=new ReadOnlySpan<char>(name,Math.Min((int)((buffer+size-(byte*)name)/2),256));
        int end=text.IndexOf('\0');
        return end>0?text[..end]:default;
    }

    public void Read(ref StorageReading reading, ReadOnlySpan<uint> nominal,long now,bool gaming)
    {
        if(query==0 && now>=nextTry) Open(now);
        if(query==0) return;
        if(PdhCollectQueryData(query)!=0)
        {
            if(++misses>=3) {Dispose();nextTry=now+15000;}
            return;
        }
        const int Capacity=32768;
        byte* block=stackalloc byte[Capacity];
        var items=(Item*)block;
        bool inspectTop=now>=nextTop;
        double maxBytes=0;
        uint best=0;
        bool seen=false;
        for(int i=0;i<handles.Length;i++)
        {
            if(handles[i]==0 || (i==6 && !inspectTop)) continue;
            int bytes=Capacity;
            if(PdhGetFormattedCounterArrayW(handles[i],0x8200,ref bytes,out int count,block)!=0 ||
                bytes<0 || bytes>Capacity || count<=0 || count>bytes/sizeof(Item)) continue;
            for(int j=0;j<count;j++)
            {
                if(items[j].Status>1) continue;
                double n=items[j].Number;
                if(!double.IsFinite(n) || n<0) continue;
                var name=Name(block,bytes,items[j].Name);
                if(name.IsEmpty) continue;
                if(i==5)
                {
                    // Per logical CPU, normalized against that CPU's nominal MHz. No claim of instantaneous turbo peaks.
                    if(!name.StartsWith("0,",StringComparison.Ordinal) || !int.TryParse(name[2..],NumberStyles.None,CultureInfo.InvariantCulture,out int cpu) || (uint)cpu>=nominal.Length) continue;
                    double mhz=n*nominal[cpu]/100;
                    if(mhz is >0 and <10000 && !(reading.PeakMHz>=mhz)) reading.PeakMHz=mhz;
                    continue;
                }
                if(i==6)
                {
                    if(n<=maxBytes || !name.StartsWith("pid_",StringComparison.Ordinal)) continue;
                    int end=name[4..].IndexOf('_');
                    if(end>0 && uint.TryParse(name.Slice(4,end),NumberStyles.None,CultureInfo.InvariantCulture,out uint id) && id!=0)
                    {
                        maxBytes=n;
                        best=id;
                    }
                    continue;
                }
                int cut=name.IndexOf(' ');
                if(!int.TryParse(cut>0?name[..cut]:name,NumberStyles.None,CultureInfo.InvariantCulture,out int number)) continue;
                seen=true;
                if(number==reading.System.Number) Assign(ref reading.A,i,n);
                if(number==reading.Extra.Number) Assign(ref reading.B,i,n);
            }
        }
        if(seen) misses=0;
        else if(++misses>=8) {Dispose();nextTry=now+5000;}
        if(inspectTop)
        {
            nextTop=now+(gaming?9500:4500);
            double mib=Math.Round(maxBytes/1048576);
            if(best!=topId || mib!=topAmount)
            {
                string exe=SensorUtil.Image(best);
                top=best==0?"":(exe.Length>0?exe:"PID "+best)+" · "+mib.ToString("F0",CultureInfo.InvariantCulture)+" MiB";
                topId=best;topAmount=mib;
            }
        }
        reading.Top=top;
    }

    internal void Suspend()
    {
        if(query!=0) Dispose();
        nextTop=nextTry=0;
        top="";topId=0;topAmount=0;
    }
    public void Dispose()
    {
        if(query!=0) PdhCloseQuery(query);
        query=0;misses=0;
    }
}
