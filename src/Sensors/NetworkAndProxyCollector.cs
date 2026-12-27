#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Pulse;

internal struct NetworkReading
{
    internal double Down=double.NaN, Up=double.NaN, TunDown=double.NaN, TunUp=double.NaN;
    internal string Tun="", Source="", Top="";
    public NetworkReading() {}
    internal readonly void Publish(Sample s)
    {
        s.Down=Down;s.Up=Up;s.TunDown=TunDown;s.TunUp=TunUp;
        s.Tun=Tun;s.NetSource=Source;s.NetTop=Top;
    }
}

/// <summary>Discover interfaces by LUID, refresh only active rows in between inventory passes.</summary>
internal sealed unsafe class NetworkAndProxyCollector
{
    [StructLayout(LayoutKind.Explicit,Size=1352)] // MIB_IF_ROW2 in the x64 Windows SDK
    private struct Row
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(28)] public fixed char Alias[257];
        [FieldOffset(542)] public fixed char Description[257];
        [FieldOffset(1128)] public uint Type;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public uint Status;
        [FieldOffset(1208)] public ulong Received;
        [FieldOffset(1280)] public ulong Sent;
    }
    [DllImport("iphlpapi.dll")] private static extern uint GetIfTable2(out byte* table);
    [DllImport("iphlpapi.dll")] private static extern uint GetIfEntry2(Row* row);
    [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(void* ptr);
    private struct Previous
    {
        public ulong Luid, In, Out;
        public bool Tunnel;
        public long Time;
    }
    private readonly Previous[] devices=new Previous[32], buffer=new Previous[32];
    private int count;
    private long nextInventory;
    private string tunnel="未检测到隧道";

    private static ReadOnlySpan<char> Text(char* data)
    {
        var value=new ReadOnlySpan<char>(data,257);
        int n=value.IndexOf('\0');
        return n<0?default:value[..n];
    }

    private static readonly string[] TunnelHints=
    {
        "Wintun","WireGuard","TUN Adapter","TUN Interface","QMTAP","TAP-Windows","OpenVPN",
        "Mihomo","Clash","sing-box","singbox","Tailscale","ZeroTier","v2ray","Netch","Meta Tunnel",
        "tun2socks","ProtonVPN","Fortinet","AnyConnect","Windscribe","SoftEther","utun"
    };

    private static bool Tunnel(Row* row)
    {
        var description=Text(row->Description);
        var alias=Text(row->Alias);
        if (alias.Equals("tun",StringComparison.OrdinalIgnoreCase)) return true;
        foreach(string hint in TunnelHints)
            if(description.Contains(hint,StringComparison.OrdinalIgnoreCase) || alias.Contains(hint,StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void Accumulate(Row* row,ref Previous entry,long stamp,ref NetworkReading result)
    {
        if(entry.Time>0 && stamp>entry.Time && stamp-entry.Time<5*Stopwatch.Frequency && row->Received>=entry.In && row->Sent>=entry.Out)
        {
            double factor=Stopwatch.Frequency/(1024d*(stamp-entry.Time));
            double down=(row->Received-entry.In)*factor, up=(row->Sent-entry.Out)*factor;
            if(entry.Tunnel)
            {
                if(!double.IsFinite(result.TunDown)) result.TunDown=result.TunUp=0;
                result.TunDown+=down; result.TunUp+=up;
            }
            else
            {
                if(!double.IsFinite(result.Down)) result.Down=result.Up=0;
                result.Down+=down; result.Up+=up;
            }
        }
        entry.Time=stamp;entry.In=row->Received;entry.Out=row->Sent;
    }

    private void Inventory(long now,long stamp,ref NetworkReading result)
    {
        nextInventory=now+12500;
        if(GetIfTable2(out byte* table)!=0 || table==null) {count=0;nextInventory=now+2000;tunnel="接口不可用";return;}
        try
        {
            int n=*(int*)table, used=0;
            if(n<0 || n>65536){count=0;return;}
            Row* rows=(Row*)(table+8);
            bool found=false, up=false;
            for(int i=0;i<n && used<devices.Length;i++)
            {
                Row* row=rows+i;
                if(row->Luid==0 || row->Type==24 || (row->Flags&0x82)!=0) continue;
                bool tunnelRow=Tunnel(row);
                found|=tunnelRow;
                if(row->Status!=1) continue;
                if(!tunnelRow && ((row->Flags&1)==0 || row->Type is not(6 or 71 or 243 or 244))) continue;
                up|=tunnelRow;
                var prior=new Previous{Luid=row->Luid,Tunnel=tunnelRow};
                for(int j=0;j<count;j++)
                    if(devices[j].Luid==prior.Luid && devices[j].Tunnel==prior.Tunnel){prior=devices[j];break;}
                Accumulate(row,ref prior,stamp,ref result);
                buffer[used++]=prior;
            }
            Array.Copy(buffer,devices,used);
            count=used;
            tunnel=up?"隧道接口在线":found?"隧道接口离线":"未检测到隧道";
            if(used==0) nextInventory=now+2500;
        }
        finally {FreeMibTable(table);}
    }

    public NetworkReading Read(long now)
    {
        var result=new NetworkReading();
        long stamp=Stopwatch.GetTimestamp();
        if(now>=nextInventory) Inventory(now,stamp,ref result);
        else
        {
            for(int i=0;i<count;i++)
            {
                ref Previous active=ref devices[i];
                Row row=default;
                row.Luid=active.Luid;
                if(GetIfEntry2(&row)!=0 || row.Status!=1 || row.Luid!=active.Luid)
                {
                    active.Time=0;
                    nextInventory=0;
                    if(active.Tunnel) tunnel="隧道状态变化";
                    continue;
                }
                Accumulate(&row,ref active,stamp,ref result);
            }
        }
        result.Tun=tunnel;
        NetworkTop.Read(now,result.Down+result.Up,out result.Source,out result.Top);
        return result;
    }

    public void Suspend() {count=0;nextInventory=0;}
}

internal readonly struct ProbeTarget
{
    internal readonly uint Ip;
    internal readonly ushort Port, Proxy;
    internal readonly byte[] Request;
    internal bool Disabled => Ip==0;
    internal string Label => Disabled?"关闭":Proxy!=0?"本机 HTTP CONNECT":Port!=0?"TCP · 系统路由":"ICMP · 系统路由";

    private ProbeTarget(uint ip,ushort port,ushort proxy,byte[] request)
    {
        Ip=ip;Port=port;Proxy=proxy;Request=request;
    }
    private static bool ParsePort(ReadOnlySpan<char> value,out ushort port)
    {
        port=0;
        return value.Length is >=1 and <=5 && value[0]!='0' &&
               ushort.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out port) && port!=0;
    }

    internal static bool Parse(string? input,bool second,out ProbeTarget target)
    {
        target=default;
        if(input==null || input.Length>100) return false;
        var value=input.AsSpan().Trim();
        if(value.IsEmpty) return true;
        const string prefix="http://127.0.0.1:";
        ushort proxy=0,port=0;
        if(second && value.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
        {
            value=value[prefix.Length..];
            int slash=value.IndexOf('/');
            if(slash<1 || !ParsePort(value[..slash],out proxy)) return false;
            value=value[(slash+1)..];
        }
        int colon=value.IndexOf(':');
        var address=colon<0?value:value[..colon];
        if(colon>=0 && !ParsePort(value[(colon+1)..],out port)) return false;
        if(proxy!=0 && port==0) return false;
        uint ip=0;
        for(int i=0;i<4;i++)
        {
            int dot=address.IndexOf('.');
            if(i<3 && dot<=0 || i==3 && dot>=0) return false;
            ReadOnlySpan<char> part=i<3?address[..dot]:address;
            if(part.Length is <1 or >3 || (part.Length>1 && part[0]=='0')) return false;
            uint number=0;
            foreach(char c in part)
            {
                if(c<'0' || c>'9') return false;
                number=number*10+(uint)(c-'0');
            }
            if(number>255 || (i==0 && (number==0 || number>=224)) || (i==3 && number==255)) return false;
            ip|=number<<(8*i);
            if(i<3) address=address[(dot+1)..];
        }
        byte[] bytes=Array.Empty<byte>();
        if(proxy!=0)
        {
            // The local proxy sees only an explicit numeric destination, never credentials, app data or URLs.
            uint a=ip&255,b=(ip>>8)&255;
            if(a is 10 or 127 || (a==192 && b==168) || (a==169 && b==254) || (a==172 && b is >=16 and <=31)) return false;
            string dest=new(value);
            bytes=Encoding.ASCII.GetBytes("CONNECT "+dest+" HTTP/1.1\r\nHost: "+dest+"\r\n\r\n");
        }
        target=new ProbeTarget(ip,port,proxy,bytes);
        return true;
    }
}

internal struct Latency
{
    internal double Rtt=double.NaN, Jitter=double.NaN, Loss=double.NaN;
    public Latency() {}
}

internal sealed class ProbeHistory
{
    private readonly double[] items=new double[20];
    private int length, position;
    internal void Clear(){length=position=0;}
    internal Latency Add(double ms)
    {
        items[position]=ms;
        position=(position+1)%items.Length;
        if(length<items.Length) length++;
        int failures=0,pairs=0;
        double sum=0,prev=double.NaN;
        for(int i=0;i<length;i++)
        {
            double next=items[(position+items.Length-length+i)%items.Length];
            if(!double.IsFinite(next)) failures++;
            else if(double.IsFinite(prev)){sum+=Math.Abs(next-prev);pairs++;}
            prev=next;
        }
        return new Latency{Rtt=ms,Jitter=pairs>0 ? sum/pairs : double.NaN,Loss=100.0*failures/length};
    }
}

/// <summary>Optional probes are on a separate thread. No DNS, redirects, proxy discovery or HTTP payloads.</summary>
internal sealed unsafe class ProbeWorker : IDisposable
{
    private const int TimeoutMs=850;
    [DllImport("iphlpapi.dll")] private static extern nint IcmpCreateFile();
    [DllImport("iphlpapi.dll")] private static extern int IcmpCloseHandle(nint handle);
    [DllImport("iphlpapi.dll")] private static extern int IcmpSendEcho(nint handle,uint ip,void* payload,ushort payloadBytes,nint options,void* reply,uint size,uint timeout);
    [DllImport("ws2_32.dll")] private static extern int WSAStartup(ushort version,void* info);
    [DllImport("ws2_32.dll")] private static extern int WSACleanup();
    [DllImport("ws2_32.dll")] private static extern int WSAGetLastError();
    [DllImport("ws2_32.dll")] private static extern nint WSASocketW(int af,int type,int protocol,nint info,uint group,uint flags);
    [DllImport("ws2_32.dll")] private static extern int ioctlsocket(nint socket,uint command,ref uint param);
    [DllImport("ws2_32.dll")] private static extern int WSAPoll(Poll* sockets,uint count,int timeout);
    [DllImport("ws2_32.dll")] private static extern int connect(nint socket,IpAddress* address,int size);
    [DllImport("ws2_32.dll")] private static extern int getsockopt(nint socket,int level,int name,out int error,ref int bytes);
    [DllImport("ws2_32.dll")] private static extern int send(nint socket,byte* buffer,int size,int flags);
    [DllImport("ws2_32.dll")] private static extern int recv(nint socket,byte* buffer,int size,int flags);
    [DllImport("ws2_32.dll")] private static extern int closesocket(nint socket);
    [StructLayout(LayoutKind.Sequential)] private struct IpAddress {public ushort Family,Port;public uint Ip;public long Padding;}
    [StructLayout(LayoutKind.Sequential)] private struct Poll { public nint Socket;public short Events,Ready; }

    private readonly object sync=new();
    private readonly AutoResetEvent signal=new(false);
    private readonly ProbeHistory first=new(), second=new();
    private Thread? worker;
    private long next, fresh, version;
    private volatile bool stopping;
    private bool busy, active;
    private Latency a=new(), b=new();
    private string direct="",proxy="",description="双路探测关闭";
    private ProbeTarget left,right;

    private static double Echo(in ProbeTarget target)
    {
        nint icmp=IcmpCreateFile();
        if(icmp==-1 || icmp==0) return double.NaN;
        try
        {
            uint* reply=stackalloc uint[32];
            return IcmpSendEcho(icmp,target.Ip,null,0,0,reply,128,TimeoutMs)>0 && reply[1]==0 && reply[0]==target.Ip
                ? reply[2] : double.NaN;
        }
        finally {IcmpCloseHandle(icmp);}
    }

    private static bool Ready(nint handle,short events,long start)
    {
        var p=new Poll{Socket=handle,Events=events};
        int timeout=TimeoutMs-(int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return timeout>0 && WSAPoll(&p,1,timeout)>0 && (p.Ready & events)!=0 && (p.Ready & 5)==0;
    }

    private static double Tcp(in ProbeTarget t)
    {
        nint socket=WSASocketW(2,1,6,0,0,0x80);
        if(socket==-1) return double.NaN;
        try
        {
            uint nonblocking=1;
            if(ioctlsocket(socket,0x8004667e,ref nonblocking)!=0) return double.NaN;
            ushort port=t.Proxy!=0?t.Proxy:t.Port;
            IpAddress endpoint=new(){Family=2,Port=(ushort)((port<<8)|(port>>8)),Ip=t.Proxy!=0?0x0100007fu:t.Ip};
            long start=Stopwatch.GetTimestamp();
            if(connect(socket,&endpoint,sizeof(IpAddress))!=0)
            {
                if(WSAGetLastError()!=10035 || !Ready(socket,0x10,start)) return double.NaN;
                int size=4;
                if(getsockopt(socket,65535,0x1007,out int error,ref size)!=0 || error!=0) return double.NaN;
            }
            if(t.Proxy!=0)
            {
                fixed(byte* request=t.Request)
                {
                    if(send(socket,request,t.Request.Length,0)!=t.Request.Length) return double.NaN;
                }
                byte* data=stackalloc byte[256];
                int count=0;
                while(count<13)
                {
                    if(!Ready(socket,0x100,start)) return double.NaN;
                    int n=recv(socket,data+count,256-count,0);
                    if(n<=0) return double.NaN;
                    count+=n;
                }
                var response=new ReadOnlySpan<byte>(data,count);
                if(!(response.StartsWith("HTTP/1.1 200 "u8) || response.StartsWith("HTTP/1.0 200 "u8))) return double.NaN;
            }
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        finally {closesocket(socket);}
    }

    private static double Probe(in ProbeTarget t,bool sockets)
    {
        if(t.Disabled) return double.NaN;
        try{return t.Port==0?Echo(t):sockets?Tcp(t):double.NaN;}
        catch{return double.NaN;}
    }

    private void Run()
    {
        byte* data=stackalloc byte[512];
        bool started=WSAStartup(0x202,data)==0;
        try
        {
            while(!stopping)
            {
                signal.WaitOne();
                long rev;
                ProbeTarget x,y;
                lock(sync)
                {
                    if(stopping) break;
                    rev=version;x=left;y=right;
                    if(!active) {busy=false;continue;}
                }
                double r1=Probe(x,started), r2=double.NaN;
                lock(sync) if(rev!=version || stopping){busy=false;continue;}
                r2=Probe(y,started);
                lock(sync)
                {
                    if(rev==version)
                    {
                        a=x.Disabled ? new Latency() : first.Add(r1);
                        b=y.Disabled ? new Latency() : second.Add(r2);
                        fresh=Environment.TickCount64;
                    }
                    busy=false;
                }
            }
        }
        finally {if(started) WSACleanup();}
    }

    internal void Tick(Sample s,long now,bool idle,string directTarget,string proxyTarget)
    {
        if(idle) directTarget=proxyTarget="";
        lock(sync)
        {
            if(directTarget!=direct || proxyTarget!=proxy)
            {
                version++;
                direct=directTarget;proxy=proxyTarget;
                first.Clear();second.Clear();
                fresh=next=0;
                bool valid=ProbeTarget.Parse(direct,false,out left) && ProbeTarget.Parse(proxy,true,out right);
                active=valid && (!left.Disabled || !right.Disabled);
                description=!valid?"探测配置无效":active?"A "+left.Label+"  B "+right.Label:"双路探测关闭";
            }
            s.PingSource=description;
            if(!active || stopping) return;
            if(worker==null)
            {
                worker=new Thread(Run){IsBackground=true,Name="Pulse · latency",Priority=ThreadPriority.BelowNormal};
                worker.Start();
            }
            if(now>=next && !busy)
            {
                busy=true;next=now+2900;
                signal.Set();
            }
            if(fresh==0 || now-fresh>8000) return;
            s.Ping=a.Rtt;s.Jitter=a.Jitter;s.Loss=a.Loss;
            s.ProxyPing=b.Rtt;s.ProxyJitter=b.Jitter;s.ProxyLoss=b.Loss;
        }
    }

    public void Dispose()
    {
        lock(sync){if(stopping) return;stopping=true;signal.Set();}
        if(worker==null || worker.Join(1000)) signal.Dispose();
    }
}
