#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Lightweight Windows display miniport query path. This avoids the driver library's very
/// large init cache while HWiNFO is providing the core metrics. Uses adapter statistics only.
/// Does not open game handles, create a graphics context, attach to surfaces or issue commands.
/// </summary>
internal sealed unsafe class WddmCollector : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct Adapter { public uint Handle,Low,High,Sources,Move; }
    [StructLayout(LayoutKind.Sequential)] private struct List { public uint Count;public Adapter* Items; }
    [StructLayout(LayoutKind.Sequential)] private struct Query { public uint Handle,Type;public void* Buffer;public uint Size; }
    [StructLayout(LayoutKind.Explicit,Size=0x328)]
    private struct Stats
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Low;
        [FieldOffset(8)] public uint High;
        [FieldOffset(24)] public long GlobalRunning;
        [FieldOffset(28)] public uint Nodes;
        [FieldOffset(0x320)] public uint Node;
    }
    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(List* list);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(Query* query);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryStatistics(Stats* stats);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(uint* handle);

    private Adapter active;
    private int nodeCount, graphics, maxFan;
    private long retry;
    private readonly byte[] kinds=new byte[64];
    private readonly long[] ticks=new long[64], previous=new long[64];

    private static bool Get(uint handle,uint type,void* p,uint size)
    {
        var q=new Query{Handle=handle,Type=type,Buffer=p,Size=size};
        return D3DKMTQueryAdapterInfo(&q)==0;
    }

    private static Stats Request(Adapter device,uint type,uint node=0) =>
        new(){Type=type,Low=device.Low,High=device.High,Node=node};

    private static bool Nvidia(Adapter device)
    {
        // Remote display adapters can share the same physical vendor ID. Confirm the description as well.
        uint* id=stackalloc uint[7];id[0]=0;
        if(!Get(device.Handle,31,id,28) || id[1]!=0x10de) return false;
        char* name=stackalloc char[4096];
        return Get(device.Handle,65,name,8192) &&
               new ReadOnlySpan<char>(name,6).Equals("NVIDIA",StringComparison.OrdinalIgnoreCase);
    }

    private bool Open()
    {
        Adapter* entries=stackalloc Adapter[16];
        var list=new List{Count=16,Items=entries};
        if(D3DKMTEnumAdapters2(&list)!=0 || list.Count>16) return false;
        try
        {
            for(int i=0;i<list.Count;i++)
            {
                if(!Nvidia(entries[i])) continue;
                var info=Request(entries[i],0);
                if(D3DKMTQueryStatistics(&info)!=0 || info.Nodes is 0 or >64) continue;
                active=entries[i];entries[i].Handle=0;
                nodeCount=(int)info.Nodes;
                break;
            }
        }
        finally
        {
            for(int i=0;i<list.Count;i++) if(entries[i].Handle!=0) D3DKMTCloseAdapter(&entries[i].Handle);
        }
        if(active.Handle==0) return false;

        graphics=-1;
        Array.Clear(ticks);
        byte* data=stackalloc byte[80];
        for(int i=0;i<nodeCount;i++)
        {
            // D3DKMT_NODEMETADATA wraps a packed DXGK_NODEMETADATA, including its two BOOLEAN flags.
            new Span<byte>(data,80).Clear();
            *(uint*)data=(uint)i;
            kinds[i]=0;
            if(!Get(active.Handle,25,data,78)) continue;
            uint type=*(uint*)(data+4);
            if(type==1 && graphics==-1) graphics=i;
            if(type is 2 or 3) kinds[i]=(byte)type;
        }
        *(uint*)data=0;
        maxFan=Get(active.Handle,63,data,40)?*(int*)(data+24):0;
        return true;
    }

    internal GpuReading Read(long now)
    {
        var reading=new GpuReading();
        if(active.Handle==0)
        {
            if(now<retry) return reading;
            retry=now+30000;
            if(!Open()) return reading;
        }
        byte* settings=stackalloc byte[64];
        new Span<byte>(settings,64).Clear();
        if(Get(active.Handle,62,settings,64))
        {
            ulong mem=*(ulong*)(settings+8);
            uint rpm=*(uint*)(settings+48),temp=*(uint*)(settings+56);
            if(mem is >0 and <=50000000000) reading.MemoryClock=mem/1000000d;
            if(temp is >0 and <=1500) reading.Temperature=temp/10d;
            if(rpm<=30000 && (maxFan>0 || rpm>0))
            {
                reading.Rpm=rpm;
                if(maxFan is >0 and <=30000 && rpm<=maxFan*2) reading.Fan=rpm*100.0/maxFan;
            }
        }
        else {Dispose();retry=now+10000;return reading;}

        if(graphics>=0)
        {
            new Span<byte>(settings,64).Clear();
            *(uint*)settings=(uint)graphics;
            if(Get(active.Handle,61,settings,56))
            {
                ulong hz=*(ulong*)(settings+8);
                if(hz is >0 and <=10000000000) reading.Clock=hz/1000000d;
            }
        }

        long timestamp=Stopwatch.GetTimestamp();
        for(int i=0;i<nodeCount;i++)
        {
            if(kinds[i]==0) continue;
            var request=Request(active,5,(uint)i);
            if(D3DKMTQueryStatistics(&request)!=0 || request.GlobalRunning<0) {ticks[i]=0;continue;}
            // WDDM RunningTime counts 100-ns intervals on Windows 10. Expose the busiest video node of each type.
            long prior=ticks[i], elapsed=timestamp-prior, diff=request.GlobalRunning-previous[i];
            ticks[i]=timestamp;
            previous[i]=request.GlobalRunning;
            if(prior==0 || elapsed<=0 || elapsed>Stopwatch.Frequency*5 || diff<0) continue;
            double percent=diff*(Stopwatch.Frequency/100000d)/elapsed;
            if(percent>120) continue;
            percent=Math.Min(100,percent);
            if(kinds[i]==2 && !(reading.Decoder>=percent)) reading.Decoder=percent;
            if(kinds[i]==3 && !(reading.Encoder>=percent)) reading.Encoder=percent;
        }
        return reading;
    }
    public void Dispose()
    {
        uint handle=active.Handle;
        if(handle!=0) D3DKMTCloseAdapter(&handle);
        active=default;
    }
}
