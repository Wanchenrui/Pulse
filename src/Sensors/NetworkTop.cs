#nullable enable
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

/// <summary>
/// Joins Pulse's existing real-time ETW session. Only TCP/UDP send and receive byte counts
/// are kept. Never writes packet contents, addresses, ports, URLs or raw events. Rankings
/// include local tunnel work and are not a decomposition of the physical adapter counter.
/// </summary>
internal static unsafe class NetworkTop
{
    private static readonly Guid Provider=new("7dd42a49-5329-4832-8dfd-43d979153a88");
    [StructLayout(LayoutKind.Sequential)]
    private struct Descriptor {public ulong Pointer; public uint Size,Type;}
    [StructLayout(LayoutKind.Sequential)]
    private struct Options {public uint Version,Property,Control;public Guid Source;public Descriptor* Descriptors;public uint Count;}
    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong session,Guid* provider,uint command,byte level,ulong any,ulong all,uint timeout,Options* options);

    private struct Entry { public uint Pid; public long Bytes; }
    private static readonly object State=new(), Counters=new();
    private static readonly Entry[] Current=new Entry[256];
    private static readonly Entry[] Best=new Entry[3];
    private static readonly string[] Names=new string[3];
    private static readonly uint[] Ids=new uint[3];
    private static readonly long[] KiB=new long[3];
    private static ulong owner;
    private static long started, retry, lastNameRefresh, totalBytes, lastRanking;
    private static int rate, failures;
    private static volatile bool enabled, overloaded;
    internal static readonly AutoResetEvent Saturated=new(false);
    private static bool approximate;
    private static string ranking="", description="只统计网卡总流量";
    // This provider can produce one event per packet. Give presentation events priority.
    private const int MaxEventsPerWindow=4096;

#if SENSOR_TEST
    // Exercise the burst and reconnect state machine with local counters and no ETW provider.
    private const ulong ReplaySession=ulong.MaxValue;
    internal static void BeginReplay()
    {
        if(owner!=0) throw new InvalidOperationException("Replay requires an isolated collector");
        Attach(ReplaySession);
    }
    internal static void EndReplay()=>Detach(ReplaySession);
#endif
    private static bool Select(bool on)
    {
        if(owner==0) return false;
#if SENSOR_TEST
        if(owner==ReplaySession) return true;
#endif
        Guid id=Provider;
        ushort* ids=stackalloc ushort[]{1,8,10,11,26,27,42,43,58,59};
        var d=new Descriptor{Pointer=(ulong)ids,Size=20,Type=0x80000200};
        var options=new Options{Version=2,Descriptors=on?&d:null,Count=on?1u:0u};
        // Explicit keyword masks IPv4 and IPv6 plus the event ID whitelist.
        return EnableTraceEx2(owner,&id,on?1u:0u,5,on?0x30UL:0UL,0,150,&options)==0;
    }

    private static void Clear(long now,bool keep=false)
    {
        lock(Counters)
        {
            Array.Clear(Current);
            rate=0;
            if(!keep)
            {
                Array.Clear(Ids);Array.Clear(KiB);
                ranking="";approximate=false;lastRanking=0;
            }
            started=now;
            overloaded=false;
        }
    }

    private static void Connect(long now,bool keep=false)
    {
        Clear(now,keep);
        enabled=Select(true);
        if(enabled) {description=approximate?"ETW · 流量抽样":"ETW · TCP + UDP";failures=0;}
        else {description="ETW 网络受限";retry=now+SensorUtil.Backoff(failures++);}
    }

    internal static void Attach(ulong session)
    {
        if(session==0) return;
        lock(State)
        {
            owner=session;
            Connect(Environment.TickCount64);
        }
    }

    internal static void Detach(ulong session)
    {
        lock(State)
        {
            if(owner!=session) return;
            enabled=false;
            owner=0;
            description="ETW 休眠";
            Clear(Environment.TickCount64);
        }
    }

    private static bool IsLocal(byte* addr)
    {
        // ::1 or IPv4-mapped 127/8. Addresses never leave the ETW callback.
        if(*(ulong*)addr!=0) return false;
        return (*(uint*)(addr+8)==0 && *(uint*)(addr+12)==0x01000000) ||
               (*(uint*)(addr+8)==0xffff0000 && addr[12]==127);
    }

    internal static bool Observe(Guid provider,ushort id,nint data,ushort size)
    {
        if(provider!=Provider) return false;
        if(!enabled || overloaded || data==0 || size<16 || id is not(10 or 11 or 26 or 27 or 42 or 43 or 58 or 59)) return true;
        // This provider puts the owner PID in the payload, not necessarily in EVENT_HEADER.
        byte* b=(byte*)data;
        uint pid=*(uint*)b, amount=*(uint*)(b+4);
        if(pid==0 || pid>int.MaxValue || amount==0) return true;
        if(id is 26 or 27 or 58 or 59)
        {
            if(size<40 || IsLocal(b+8) || IsLocal(b+24)) return true;
        }
        else if(b[8]==127 || b[12]==127) return true;
        lock(Counters)
        {
            if(++rate>MaxEventsPerWindow) {overloaded=true;Saturated.Set();return true;}
            int index=(int)((pid>>2)&255);
            for(int tries=0;tries<32;tries++)
            {
                ref Entry e=ref Current[index];
                if(e.Pid==0 || e.Pid==pid)
                {
                    e.Pid=pid;
                    e.Bytes+=amount;
                    return true;
                }
                index=(index+1)&255;
            }
            overloaded=true;
            Saturated.Set();
        }
        return true;
    }

    private static void Rank()
    {
        Array.Clear(Best);
        totalBytes=0;
        foreach(var item in Current)
        {
            totalBytes+=item.Bytes;
            if(item.Bytes<=Best[2].Bytes) continue;
            int i=2;
            while(i>0 && item.Bytes>Best[i-1].Bytes){Best[i]=Best[i-1];i--;}
            Best[i]=item;
        }
        Array.Clear(Current);
        rate=0;
    }

    private static string Format(long ms,long now,bool sampled)
    {
        bool changed=sampled!=approximate || lastRanking==0;
        approximate=sampled;
        lastRanking=now;
        string text="";
        for(int i=0;i<3;i++)
        {
            var item=Best[i];
            long amount=sampled ? (long)Math.Round(item.Bytes*100.0/Math.Max(1,totalBytes)) :
                (long)Math.Round(item.Bytes*1000.0/(1024*Math.Max(ms,1)));
            bool newPid=item.Pid!=Ids[i];
            if(newPid || amount!=KiB[i]) changed=true;
            if(newPid || now-lastNameRefresh>10000)
            {
                string name=item.Pid==0 ? "" : SensorUtil.Image(item.Pid);
                if(name.Length==0 && item.Pid!=0) name="PID"+item.Pid.ToString(CultureInfo.InvariantCulture);
                if(name!=Names[i]) changed=true;
                Names[i]=name;
            }
            Ids[i]=item.Pid;KiB[i]=amount;
        }
        if(now-lastNameRefresh>10000) lastNameRefresh=now;
        if(!changed) return ranking;
        for(int i=0;i<3 && Ids[i]!=0;i++)
        {
            string speed=sampled ? (KiB[i]==0?"<1":KiB[i].ToString(CultureInfo.InvariantCulture))+"% 样本流量" :
                         KiB[i]>=1024 ? (KiB[i]/1024.0).ToString("F1",CultureInfo.InvariantCulture)+" MiB/s" :
                         KiB[i]==0 ? "<1 KiB/s" : KiB[i].ToString(CultureInfo.InvariantCulture)+" KiB/s";
            text+=(i==0?"":"\n")+Names[i]+"  "+speed;
        }
        return text;
    }

    // Release only the network provider, never the ETW session or presentation providers.
    // Under heavy traffic, publish the first bounded burst as shares, not fictitious KiB/s.
    internal static void Limit(long now)
    {
        lock(State)
        {
            if(owner==0 || !enabled || !overloaded) return;
            enabled=false;
            Select(false);
            lock(Counters) Rank();
            ranking=Format(now-started,now,true);
            description="ETW · 流量抽样";
            retry=now+4400;
        }
    }

    internal static void Read(long now,double adapterKiB,out string source,out string top)
    {
        lock(State)
        {
            source=description;top="";
            if(owner==0) return;
            if(enabled && overloaded) Limit(now);
            if(!enabled && (now>=retry || approximate && adapterKiB<256 && now-lastRanking>1600)) Connect(now,true);
            source=description;
            long elapsed=now-started;
            if(enabled && elapsed>=2500)
            {
                lock(Counters) Rank();
                ranking=elapsed<=8000 ? Format(elapsed,now,false) : "";
                description=source="ETW · TCP + UDP";
                started=now;
            }
            if(now-lastRanking<=8500) top=ranking;
        }
    }
}
