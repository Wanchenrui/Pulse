#nullable enable
using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Reads the native PerfLib block used by PDH. This keeps the full PDH localization catalog
/// out of the resident process. All field offsets are taken from the returned object schema;
/// malformed, missing and reset counters never become fabricated zeros. Windows x64 only.
/// </summary>
internal sealed unsafe class NativeCounters : IDisposable
{
    private static readonly nint PerformanceData=unchecked((int)0x80000004);
    [DllImport("advapi32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    private static extern int RegQueryValueExW(nint key,string name,nint reserved,nint type,byte* output,ref int bytes);
    [DllImport("advapi32.dll")] private static extern int RegCloseKey(nint key);

    private struct Disk
    {
        public long Time;
        public ulong Read,Write,Transfer;
        public uint Ops,Count;
        public int DiskId;
    }
    private struct Core {public ulong Numerator;public uint Denominator;public long Stamp;}
    private readonly Core[] cores=new Core[64];
    private Disk first,second;
    private int physical,processor,gpu,queue,ops,transfer,read,write,performance,dedicated;
    private string every="",full="",top="";
    private long previousStamp,nextTop;
    private uint topPid;
    private int topMiB;
    private bool opened;
    private int failures;
    internal bool Unavailable {get;private set;}

    private static int I(ReadOnlySpan<byte> b,int n) => BinaryPrimitives.ReadInt32LittleEndian(b[n..]);
    private static uint U(ReadOnlySpan<byte> b,int n) => BinaryPrimitives.ReadUInt32LittleEndian(b[n..]);
    private static ulong Q(ReadOnlySpan<byte> b,int n) => BinaryPrimitives.ReadUInt64LittleEndian(b[n..]);
    private static long T(ReadOnlySpan<byte> b,int n) => BinaryPrimitives.ReadInt64LittleEndian(b[n..]);
    private static bool Number(ReadOnlySpan<char> digits,out int n) => int.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out n);

    private static ReadOnlySpan<char> Next(ref ReadOnlySpan<char> text)
    {
        int length=text.IndexOf('\0');
        if(length<0){text=default;return default;}
        ReadOnlySpan<char> token=text[..length];
        text=text[(length+1)..];
        return token;
    }

    // Object title indexes (especially V2 providers) vary by OS installation and language.
    // Read the English table once into temporary unmanaged memory, then release it immediately.
    private bool Open()
    {
        int bytes=0;
        opened=true;
        if(RegQueryValueExW(PerformanceData,"Counter 009",0,0,null,ref bytes)!=0 || bytes is <64 or >4194304) return false;
        int capacity=bytes;
        byte* scratch=(byte*)NativeMemory.Alloc((nuint)capacity);
        try
        {
            if(RegQueryValueExW(PerformanceData,"Counter 009",0,0,scratch,ref bytes)!=0 || bytes<64 || bytes>capacity || (bytes&1)!=0) return false;
            var titles=new ReadOnlySpan<char>((char*)scratch,bytes/2);
            var list=titles;
            while(!list.IsEmpty)
            {
                var key=Next(ref list);
                var text=Next(ref list);
                if(!Number(key,out int id)) continue;
                switch(text)
                {
                    case "PhysicalDisk": physical=id;break;
                    case "Current Disk Queue Length": queue=id;break;
                    case "Disk Transfers/sec": ops=id;break;
                    case "Disk Read Bytes/sec": read=id;break;
                    case "Disk Write Bytes/sec": write=id;break;
                    case "Avg. Disk sec/Transfer": transfer=id;break;
                    case "Processor Information": processor=id;break;
                    case "% Processor Performance": performance=id;break;
                    case "GPU Process Memory": gpu=id;break;
                }
            }
            list=titles;
            while(!list.IsEmpty)
            {
                var key=Next(ref list);
                var text=Next(ref list);
                if(text.SequenceEqual("Dedicated Usage") && Number(key,out int id) && id>gpu && id-gpu<=10) dedicated=id;
            }
        }
        finally {NativeMemory.Free(scratch);}
        if(physical<=0 || processor<=0 || ops<=0 || queue<=0 || transfer<=0 || read<=0 || write<=0 ||
           performance<=0) return false;
        every=physical.ToString(CultureInfo.InvariantCulture)+" "+processor.ToString(CultureInfo.InvariantCulture);
        full=every+" "+gpu.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private void Rates(ReadOnlySpan<byte> data,ReadOnlySpan<int> fields,ref Disk old,ref DiskRates rates,int id,long stamp,long freq)
    {
        var current=new Disk
        {
            Time=stamp,Read=Q(data,fields[0]),Write=Q(data,fields[1]),Ops=U(data,fields[3]),
            Transfer=Q(data,fields[4]),Count=U(data,fields[5]),DiskId=id
        };
        rates.Queue=U(data,fields[2]);
        long dt=stamp-old.Time;
        if(old.Time>0 && old.DiskId==id && dt>0 && dt<6*freq && current.Read>=old.Read && current.Write>=old.Write &&
           current.Transfer>=old.Transfer && current.Ops>=old.Ops && current.Count>=old.Count)
        {
            double scale=(double)freq/dt;
            rates.Read=(current.Read-old.Read)*scale/1048576;
            rates.Write=(current.Write-old.Write)*scale/1048576;
            rates.Operations=(current.Ops-old.Ops)*scale;
            if(current.Count>old.Count)
                rates.Seconds=(current.Transfer-old.Transfer)/(double)freq/(current.Count-old.Count);
        }
        old=current;
    }

    private void Clock(ReadOnlySpan<byte> data,ReadOnlySpan<int> fields,ref StorageReading reading,ReadOnlySpan<uint> nominal,int id,long stamp)
    {
        if((uint)id>=cores.Length || id>=nominal.Length) return;
        ulong current=Q(data,fields[0]);
        uint count=U(data,fields[1]);
        ref Core old=ref cores[id];
        if(previousStamp>0 && old.Stamp==previousStamp && count>old.Denominator && current>=old.Numerator)
        {
            double mhz=(double)(current-old.Numerator)/(count-old.Denominator)*nominal[id]/100;
            if(mhz is >0 and <10000 && !(reading.PeakMHz>=mhz)) reading.PeakMHz=mhz;
        }
        old=new Core{Numerator=current,Denominator=count,Stamp=stamp};
    }

    private void Top(uint pid,ulong bytes)
    {
        int mib=(int)Math.Round(bytes/1048576d);
        if(pid==topPid && topMiB==mib) return;
        string name=SensorUtil.Image(pid);
        top=pid==0?"":(name.Length>0?name:"PID "+pid)+" · "+mib.ToString(CultureInfo.InvariantCulture)+" MiB";
        topPid=pid;topMiB=mib;
    }

    private bool ParseObject(ReadOnlySpan<byte> obj,ref StorageReading reading,ReadOnlySpan<uint> nominal,long stamp,long freq)
    {
        int kind=I(obj,12),definition=I(obj,4),start=I(obj,8),counters=I(obj,32),instances=I(obj,40);
        if(kind!=physical && kind!=processor && kind!=gpu) return true;
        if(start<64 || definition<start || definition>obj.Length || counters is <1 or >1024 || instances is <0 or >4096) return false;
        int slots=kind==physical?6:kind==processor?2:1;
        Span<int> field=stackalloc int[6];
        field.Clear();
        int required=4;
        bool wantBase=false;
        for(int i=0;i<counters;i++)
        {
            if(start>definition-40) return false;
            var counter=obj[start..definition];
            int bytes=I(counter,0);
            if(bytes<40 || bytes>counter.Length) return false;
            start+=bytes;
            int id=I(counter,4),size=I(counter,32),position=I(counter,36);
            uint type=U(counter,28);
            if(position<4 || position>obj.Length-size || size is not (4 or 8)) return false;
            int n=-1;
            if(kind==physical)
            {
                if(id==read && size==8 && type==0x10410500) n=0;
                else if(id==write && size==8 && type==0x10410500) n=1;
                else if(id==queue && size==4 && type==0x10000) n=2;
                else if(id==ops && size==4 && type==0x10410400) n=3;
                else if(id==transfer && size==8 && type==0x30020400) n=4;
                else if(wantBase && size==4 && type==0x40030402) n=5;
                wantBase=n==4;
            }
            else if(kind==processor)
            {
                if(id==performance && size==8 && type==0x40020500) n=0;
                else if(wantBase && size==4 && type==0x40030402) n=1;
                wantBase=n==0;
            }
            else if(id==dedicated && size==8 && type==0x10100) n=0;
            if(n>=0)
            {
                required=Math.Max(required,position+size);
                field[n]=position;
            }
        }
        for(int i=0;i<slots;i++) if(field[i]==0) return false;
        int p=definition;
        ulong most=0;
        uint winner=0;
        for(int i=0;i<instances;i++)
        {
            if(p>obj.Length-24) return false;
            int len=I(obj,p),off=I(obj,p+16),nameBytes=I(obj,p+20);
            if(len<24 || len>obj.Length-p || off<24 || nameBytes<2 || (nameBytes&1)!=0 || nameBytes>len-off) return false;
            var name=MemoryMarshal.Cast<byte,char>(obj.Slice(p+off,nameBytes-2));
            p+=len;
            if(p>obj.Length-4) return false;
            int size=I(obj,p);
            if(size<required || size>obj.Length-p) return false;
            var data=obj.Slice(p,size);
            p+=size;
            if(kind==physical)
            {
                int end=name.IndexOf(' ');
                if(!Number(end>0?name[..end]:name,out int id)) continue;
                if(id==reading.System.Number) Rates(data,field,ref first,ref reading.A,id,stamp,freq);
                if(id==reading.Extra.Number) Rates(data,field,ref second,ref reading.B,id,stamp,freq);
            }
            else if(kind==processor)
            {
                if(name.StartsWith("0,",StringComparison.Ordinal) && Number(name[2..],out int index))
                    Clock(data,field,ref reading,nominal,index,stamp);
            }
            else
            {
                ulong n=Q(data,field[0]);
                if(n<=most || n>1UL<<50 || !name.StartsWith("pid_",StringComparison.Ordinal)) continue;
                int k=name[4..].IndexOf('_');
                if(k<1 || !Number(name.Slice(4,k),out int id) || id<=0) continue;
                most=n;winner=(uint)id;
            }
        }
        if(kind==gpu) Top(winner,most);
        return true;
    }

    private bool Parse(ReadOnlySpan<byte> block,ref StorageReading reading,ReadOnlySpan<uint> nominal,bool includeGpu)
    {
        if(block.Length<88 || Q(block,0)!=0x0046005200450050UL) return false;
        int total=I(block,20),p=I(block,24),n=I(block,28);
        if(total<88 || total>block.Length || p<88 || p>=total || n is <1 or >128) return false;
        long stamp=T(block,56), frequency=T(block,64);
        if(stamp<=0 || frequency is <=0 or >10000000000) return false;
        bool haveDisk=false,haveCpu=false,haveGpu=false;
        for(int i=0;i<n;i++)
        {
            if(p>total-64) return false;
            int length=I(block,p);
            if(length<64 || length>total-p) return false;
            int kind=I(block,p+12);
            if(!ParseObject(block.Slice(p,length),ref reading,nominal,stamp,frequency)) return false;
            haveDisk|=kind==physical;haveCpu|=kind==processor;haveGpu|=kind==gpu;
            p+=length;
        }
        previousStamp=stamp;
        return haveDisk && haveCpu && (!includeGpu || haveGpu);
    }

    internal bool Read(ref StorageReading result,ReadOnlySpan<uint> nominal,long now,bool gaming,bool includeTop=false)
    {
        if(Unavailable) return false;
        if(!opened && !Open()) {Unavailable=true;Dispose();return false;}
        bool needTop=includeTop && gpu>0 && dedicated>0 && now>=nextTop;
        const int capacity=65536;
        int size=capacity;
        byte* data=stackalloc byte[capacity];
        if(RegQueryValueExW(PerformanceData,needTop?full:every,0,0,data,ref size)!=0 ||
           size<88 || size>capacity || !Parse(new ReadOnlySpan<byte>(data,size),ref result,nominal,needTop))
        {
            Suspend();
            if(++failures>=3){Unavailable=true;Dispose();}
            return false;
        }
        failures=0;
        if(needTop) nextTop=now+(gaming?60000:30000);
        result.Top=includeTop?top:"";
        result.Native=true;
        return true;
    }

    internal void Suspend()
    {
        first=second=default;
        previousStamp=nextTop=0;
        topPid=0;topMiB=0;top="";
    }
    public void Dispose()
    {
        if(opened) RegCloseKey(PerformanceData);
        opened=false;Suspend();
    }
}
