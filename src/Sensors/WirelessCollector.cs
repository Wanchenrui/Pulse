#nullable enable
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Pulse;

internal struct Peripheral
{
    internal string Name;
    internal int Percent;
    internal bool Charging;
    internal Guid Container;
    internal string? DeviceId;
}

/// <summary>
/// Query only the already running, path-checked G HUB agent bound to the IPv4 loopback.
/// Native WinHTTP avoids the full managed HTTP runtime. No redirects, proxies, cookies or
/// automatic authentication, and only two known GET paths are supported.
/// </summary>
internal sealed unsafe class GHubCollector
{
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(void* table,ref int bytes,int sort,int af,int type,int flags);
    [DllImport("winhttp.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint WinHttpOpen(string agent,uint access,nint proxy,nint bypass,uint flags);
    [DllImport("winhttp.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint WinHttpConnect(nint session,string host,ushort port,uint reserved);
    [DllImport("winhttp.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint WinHttpOpenRequest(nint connection,string method,string path,nint ver,nint referer,nint types,uint flags);
    [DllImport("winhttp.dll")] private static extern int WinHttpSetTimeouts(nint handle,int resolve,int connect,int send,int receive);
    [DllImport("winhttp.dll")] private static extern int WinHttpSetOption(nint handle,int option,void* data,int length);
    [DllImport("winhttp.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int WinHttpSendRequest(nint request,string headers,int chars,nint data,int len,int total,nuint context);
    [DllImport("winhttp.dll")] private static extern int WinHttpReceiveResponse(nint request,nint reserved);
    [DllImport("winhttp.dll")] private static extern nint WinHttpWebSocketCompleteUpgrade(nint request,nuint context);
    [DllImport("winhttp.dll")] private static extern uint WinHttpWebSocketSend(nint socket,int type,byte* data,int bytes);
    [DllImport("winhttp.dll")] private static extern uint WinHttpWebSocketReceive(nint socket,byte* data,int bytes,out int read,out int type);
    [DllImport("winhttp.dll")] private static extern uint WinHttpWebSocketShutdown(nint socket,ushort code,nint reason,int length);
    [DllImport("winhttp.dll")] private static extern uint WinHttpWebSocketClose(nint socket,ushort code,nint reason,int length);
    [DllImport("winhttp.dll")] private static extern int WinHttpCloseHandle(nint handle);

    private const int Port=9010;
    private readonly byte[] incoming=new byte[65536];
    private readonly string agentPath=(Environment.GetEnvironmentVariable("ProgramFiles")??@"C:\Program Files")+@"\LGHUB\lghub_agent.exe";
    private long deadline;

    // WinHttpSetTimeouts applies to HTTP, but synchronous WebSocketReceive can wait
    // forever after upgrade. A separate per-upgrade object prevents a delayed callback
    // from acting on a recycled handle. Only WebSocketClose may race with Receive.
    private sealed class SocketDeadline : IDisposable
    {
        private readonly Timer timer;
        private nint active;

        internal SocketDeadline(nint socket,int milliseconds)
        {
            active=socket;
            timer=new Timer(static state=>((SocketDeadline)state!).Expire(),this,milliseconds,Timeout.Infinite);
        }

        private void Expire()
        {
            lock(this)
            {
                if(active==0) return;
                WinHttpWebSocketClose(active,1000,0,0);
                active=0;
            }
        }

        internal bool Send(byte* data,int size)
        {
            lock(this) return active!=0 && WinHttpWebSocketSend(active,2,data,size)==0;
        }

        public void Dispose()
        {
            lock(this)
            {
                timer.Dispose();
                if(active!=0) WinHttpWebSocketShutdown(active,1000,0,0);
                active=0;
            }
        }
    }

    private bool Running()
    {
        const int capacity=16384;
        uint* table=stackalloc uint[capacity/4];
        int n=capacity;
        if(GetExtendedTcpTable(table,ref n,0,2,3,0)!=0 || n<4 || n>capacity || table[0]>(n-4)/24) return false;
        for(int i=0;i<table[0];i++)
        {
            uint* row=table+1+6*i;
            if(row[1]!=0x0100007f || (ushort)row[2]!=((Port>>8)|((Port&255)<<8))) continue;
            return SensorUtil.Image(row[5],true).Equals(agentPath,StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private JsonDocument? Get(nint socket,SocketDeadline guard,string path)
    {
        if(Environment.TickCount64>deadline) return null;
        ReadOnlySpan<byte> prefix="{\"msgId\":\"performancebar\",\"verb\":\"GET\",\"path\":\""u8;
        Span<byte> message=stackalloc byte[256];
        prefix.CopyTo(message);
        int count=prefix.Length+Encoding.ASCII.GetBytes(path,message[prefix.Length..]);
        message[count++]=(byte)'"';message[count++]=(byte)'}';
        fixed(byte* bytes=message) if(!guard.Send(bytes,count)) return null;
        for(int attempt=0;attempt<12 && Environment.TickCount64<=deadline;attempt++)
        {
            int used=0;
            fixed(byte* data=incoming)
            {
                while(true)
                {
                    if(used>=incoming.Length || Environment.TickCount64>deadline ||
                       WinHttpWebSocketReceive(socket,data+used,incoming.Length-used,out int received,out int type)!=0 ||
                       type is not (2 or 3) || received<=0 || received>incoming.Length-used) return null;
                    used+=received;
                    if(type==2) break;
                }
            }
            JsonDocument document=JsonDocument.Parse(incoming.AsMemory(0,used),new JsonDocumentOptions{MaxDepth=32});
            var root=document.RootElement;
            if(root.ValueKind==JsonValueKind.Object && root.TryGetProperty("path"u8,out var key) && key.ValueKind==JsonValueKind.String && key.ValueEquals(path))
            {
                if(root.TryGetProperty("result"u8,out var status) && status.ValueKind==JsonValueKind.Object &&
                   status.TryGetProperty("code"u8,out var code) && code.ValueKind==JsonValueKind.String && code.ValueEquals("SUCCESS"u8) &&
                   root.TryGetProperty("payload"u8,out var data) && data.ValueKind==JsonValueKind.Object) return document;
                document.Dispose();
                return null;
            }
            document.Dispose();
        }
        return null;
    }

    private static bool True(JsonElement obj,string key) => obj.TryGetProperty(key,out var p) && p.ValueKind==JsonValueKind.True;
    private static string Text(JsonElement obj,string key) => obj.TryGetProperty(key,out var p) && p.ValueKind==JsonValueKind.String ? p.GetString()??"" : "";
    internal static bool ValidId(string id)
    {
        if(id.Length is 0 or >96 || id is "." or "..") return false;
        foreach(char c in id) if(!char.IsAsciiLetterOrDigit(c) && c is not('.' or '-' or '_')) return false;
        return true;
    }

    internal static int Devices(JsonElement payload,Peripheral[] list,out bool sleeping)
    {
        sleeping=false;
        if(!payload.TryGetProperty("deviceInfos"u8,out var devices) || devices.ValueKind!=JsonValueKind.Array) return -1;
        int n=0;
        foreach(var entry in devices.EnumerateArray())
        {
            if(n>=list.Length) break;
            if(entry.ValueKind!=JsonValueKind.Object || !entry.TryGetProperty("capabilities"u8,out var features) ||
               features.ValueKind!=JsonValueKind.Object || !True(features,"hasBatteryStatus")) continue;
            if(Text(entry,"state")!="ACTIVE"){sleeping=true;continue;}
            string id=Text(entry,"id");
            if(!ValidId(id)) continue;
            string name=SensorUtil.Short(Text(entry,"displayName"));
            list[n++]=new Peripheral{Name=name.Length>0?name:"罗技外设",Percent=-1,DeviceId=id};
        }
        return n;
    }

    internal static void Battery(JsonElement payload,ref Peripheral device)
    {
        if(True(payload,"isBatteryRemoved")) return;
        device.Charging=True(payload,"charging");
        string ability=Text(payload,"batteryStateOfChargeSupport");
        if(ability.Length>0 && ability!="STATE_OF_CHARGE_SUPPORTED") return;
        if(payload.TryGetProperty("percentage"u8,out var value) && value.ValueKind==JsonValueKind.Number &&
            value.TryGetDouble(out double pct) && pct is >=0 and <=100) device.Percent=(int)Math.Round(pct);
    }

    internal int Collect(Peripheral[] list,out bool sleeping)
    {
        sleeping=false;
        if(!Running()) return -1;
        return Query(Port,2400,list,out sleeping);
    }

#if SENSOR_TEST
    internal int TestLoopback(ushort port,int milliseconds,Peripheral[] list) => Query(port,milliseconds,list,out _);
#endif

    private int Query(ushort port,int milliseconds,Peripheral[] list,out bool sleeping)
    {
        sleeping=false;
        deadline=Environment.TickCount64+milliseconds;
        nint session=0,connection=0,request=0,socket=0;
        try
        {
            session=WinHttpOpen("Pulse/2",1,0,0,0);
            if(session==0 || WinHttpSetTimeouts(session,500,600,700,850)==0) return -1;
            connection=WinHttpConnect(session,"127.0.0.1",port,0);
            if(connection==0) return -1;
            request=WinHttpOpenRequest(connection,"GET","/",0,0,0,0);
            uint disable=7; // Disable cookies, redirects, and Windows authentication.
            if(request==0 || WinHttpSetOption(request,63,&disable,4)==0 || WinHttpSetOption(request,114,null,0)==0 ||
               WinHttpSendRequest(request,"Origin: file://\r\nSec-WebSocket-Protocol: json\r\n",-1,0,0,0,0)==0 ||
               WinHttpReceiveResponse(request,0)==0) return -1;
            socket=WinHttpWebSocketCompleteUpgrade(request,0);
            if(socket==0) return -1;
            uint closeTimeout=150; // WINHTTP_OPTION_WEB_SOCKET_CLOSE_TIMEOUT, milliseconds
            int remaining=(int)(deadline-Environment.TickCount64);
            if(remaining<=0 || WinHttpSetOption(socket,115,&closeTimeout,4)==0) return -1;
            using var guard=new SocketDeadline(socket,remaining);
            int count;
            using(var catalog=Get(socket,guard,"/devices/list"))
            {
                if(catalog==null) return -1;
                count=Devices(catalog.RootElement.GetProperty("payload"u8),list,out sleeping);
            }
            for(int i=0;i<count;i++)
            {
                using var battery=Get(socket,guard,"/battery/"+list[i].DeviceId+"/state");
                if(battery==null) return -1;
                Battery(battery.RootElement.GetProperty("payload"u8),ref list[i]);
                list[i].DeviceId=null;
            }
            return count;
        }
        finally
        {
            if(socket!=0) WinHttpCloseHandle(socket);
            if(request!=0) WinHttpCloseHandle(request);
            if(connection!=0) WinHttpCloseHandle(connection);
            if(session!=0) WinHttpCloseHandle(session);
            Array.Clear(incoming);
        }
    }
}

/// <summary>
/// Native device property queries equivalent to the Windows Bluetooth selectors. Both
/// Classic and LE require a connected AEP, matched by container GUID to battery profiles.
/// No discovery request, radio operation, pairing, or HID access.
/// </summary>
internal static unsafe class BluetoothCollector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Key
    {
        public Guid Id; public uint Prop,Store; public nint Locale;
        public Key(string id,uint property){this=default; Id=new Guid(id);Prop=property;}
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Prop {public Key Key; public uint Type,Size;public byte* Bytes;}
    [StructLayout(LayoutKind.Sequential)]
    private struct Filter
    {
        public uint Op;public Prop Property;
        public Filter(uint op){this=default;Op=op;}
        public Filter(Key key,uint type,void* value,uint bytes)
        {
            Op=2;Property=new Prop{Key=key,Type=type,Size=bytes,Bytes=(byte*)value};
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Device {public uint Kind;public char* Id; public uint Count;public Prop* Props;}

    [DllImport("cfgmgr32.dll")] private static extern int DevGetObjects(uint type,uint flags,int requested,Key* props,int clauses,Filter* filter,out uint count,out Device* devices);
    [DllImport("cfgmgr32.dll")] private static extern void DevFreeObjects(uint count,Device* objects);
    private static readonly Key Connected=new("A35996AB-11CF-4935-8B61-A6761081ECDF",7);
    private static readonly Key AepContainer=new("E7C3FB29-CAA7-4F47-8C8B-BE59B330D4C5",2);
    private static readonly Key Protocol=new("3B2CE006-5E61-4FDE-BAB8-9B8AAC9B26DF",5);
    private static readonly Key Inquiry=new("9744311E-7951-4B2E-B6F0-ECB293CAC119",1);
    private static readonly Key Display=new("B725F130-47EF-101A-A5F1-02608C9EEBAC",10);
    private static readonly Key Container=new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C",2);
    private static readonly Key Battery=new("104EA319-6EE2-4701-BD47-8DDBF425BBE5",2);
    private static readonly Guid Classic=new("E0CBF06C-CD8B-4647-BB8A-263B43F0F974");
    private static readonly Guid Le=new("BB7BB05E-5972-42B5-94FC-76EAA7084D49");

    private static Prop Property(Device* source,Key key)
    {
        if(source->Props!=null)
        {
            for(int i=0;i<source->Count && i<16;i++)
            {
                Prop value=source->Props[i];
                if(value.Key.Id==key.Id && value.Key.Prop==key.Prop && value.Bytes!=null) return value;
            }
        }
        return default;
    }

    private static int Percent(Guid id)
    {
        var filter=new Filter(Container,13,&id,16);
        var key=Battery;
        if(DevGetObjects(3,0,1,&key,1,&filter,out uint count,out Device* devices)<0 || devices==null) return -1;
        int best=-1;
        try
        {
            for(int i=0;i<count && i<256;i++)
            {
                var d=devices+i;
                if(d->Id==null) continue;
                int n=0;while(n<8 && d->Id[n]!=0) n++;
                ReadOnlySpan<char> node=new(d->Id,n);
                if(!node.StartsWith("BTHENUM",StringComparison.OrdinalIgnoreCase) && !node.StartsWith("BTHLE",StringComparison.OrdinalIgnoreCase)) continue;
                var val=Property(d,Battery);
                int pct=val.Type switch
                {
                    3 when val.Size==1=>*val.Bytes,
                    5 when val.Size==2=>*(ushort*)val.Bytes,
                    7 when val.Size==4=>*(int*)val.Bytes,
                    _=>-1
                };
                if(pct is >=0 and <=100 && (best<0 || pct<best)) best=pct;
            }
        }
        finally {DevFreeObjects(count,devices);}
        return best;
    }

    private static bool Enumerate(Guid protocol,Peripheral[] list,ref int n)
    {
        const uint And=0x100000,EndAnd=0x200000,Or=0x300000,EndOr=0x400000;
        Key* requested=stackalloc Key[]{Connected,AepContainer,Display};
        byte yes=255,no=0;
        // Same selector as Bluetooth[LE]Device.GetDeviceSelectorFromConnectionStatus(Connected).
        Filter* f=stackalloc Filter[]{new(And),new(Protocol,13,&protocol,16),new(Or),new(Connected,17,&yes,1),new(Inquiry,17,&no,1),new(EndOr),new(EndAnd)};
        if(DevGetObjects(5,0,3,requested,7,f,out uint count,out Device* devices)<0) return false;
        if(devices==null) return count==0;
        try
        {
            for(int i=0;i<count && i<256 && n<list.Length;i++)
            {
                var connected=Property(devices+i,Connected);
                var container=Property(devices+i,AepContainer);
                if(connected.Type!=17 || connected.Size!=1 || *connected.Bytes==0 || container.Type!=13 || container.Size!=16) continue;
                Guid id=*(Guid*)container.Bytes;
                if(id==Guid.Empty) continue;
                bool duplicate=false;
                for(int k=0;k<n;k++) if(list[k].Container==id){duplicate=true;break;}
                if(duplicate) continue;
                string name="";
                var display=Property(devices+i,Display);
                if(display.Type==18 && display.Size is >=2 and <=4096)
                {
                    var chars=new ReadOnlySpan<char>((char*)display.Bytes,(int)(display.Size/2));
                    int end=chars.IndexOf('\0');
                    if(end>0) name=SensorUtil.Short(chars[..end]);
                }
                list[n++]=new Peripheral{Container=id,Name=name.Length>0?name:"蓝牙设备",Percent=Percent(id)};
            }
            return true;
        }
        finally {DevFreeObjects(count,devices);}
    }

    internal static int Collect(Peripheral[] list)
    {
        int count=0;
        bool a=Enumerate(Classic,list,ref count);
        bool b=Enumerate(Le,list,ref count);
        return a||b?count:-1;
    }
}

internal sealed class WirelessWorker : IDisposable
{
    private readonly AutoResetEvent signal=new(false);
    private readonly object gate=new();
    private readonly Peripheral[] logi=new Peripheral[12], bluetooth=new Peripheral[12], visible=new Peripheral[24];
    private readonly GHubCollector ghub=new();
    private int total, known, failures, fromHub=-1, fromBluetooth=-1;
    private long nextHub,nextBluetooth,latest;
    private bool sleeping,gaming,busy,paused;
    private volatile bool stopped;
    private string summary="正在读取外设";
    private Thread? worker;

    private void Publish(Sample s,long now)
    {
        if(latest!=0 && now-latest>50000) {s.Wireless="外设读数已过期";return;}
        s.Wireless=summary;
        if(total==0) return;
        int index=known==0 || visible[0].Percent<=15 ? 0 : (int)((now/5000)%known);
        ref Peripheral d=ref visible[index];
        s.BatteryName=d.Name;
        s.Charging=d.Charging;
        if(d.Percent>=0) s.Battery=d.Percent;
    }

    internal void Tick(Sample s,long now,bool gamingNow,bool idle)
    {
        lock(gate)
        {
            if(stopped) return;
            if(idle) {paused=true;return;}
            if(paused || gaming!=gamingNow) {nextHub=nextBluetooth=0;paused=false;gaming=gamingNow;}
            if(!busy && (now>=nextHub || !gaming && now>=nextBluetooth))
            {
                if(worker==null)
                {
                    worker=new Thread(Run){Name="Pulse · wireless",IsBackground=true,Priority=ThreadPriority.BelowNormal};
                    worker.Start();
                }
                busy=true;
                signal.Set();
            }
            Publish(s,now);
        }
    }

    private void Add(Peripheral device)
    {
        int at=total++;
        if(device.Percent>=0)
        {
            known++;
            while(at>0 && (visible[at-1].Percent<0 || visible[at-1].Percent>device.Percent))
            {
                visible[at]=visible[at-1];
                at--;
            }
        }
        visible[at]=device;
    }

    private void Complete(long now)
    {
        latest=now;total=known=0;
        for(int i=0;i<fromHub;i++) Add(logi[i]);
        if(!gaming) for(int i=0;i<fromBluetooth;i++) Add(bluetooth[i]);
        summary=total>0 ? "" : sleeping?"设备休眠或离线":gaming?"游戏中 · 蓝牙读取暂停":fromHub<0 && fromBluetooth<0?"无可用外设来源":"无在线无线设备";
        for(int i=0;i<total;i++)
        {
            ref Peripheral d=ref visible[i];
            summary+=(i==0?"":" · ")+d.Name+" "+(d.Percent<0?"--":d.Percent.ToString(CultureInfo.InvariantCulture)+"%")+(d.Charging?" 充电中":"");
        }
    }

    private void Run()
    {
        while(!stopped)
        {
            signal.WaitOne();
            long now=Environment.TickCount64;
            bool hub,bt,gamingNow;
            lock(gate)
            {
                if(stopped) return;
                if(paused){busy=false;continue;}
                gamingNow=gaming;
                hub=now>=nextHub;
                bt=!gaming && now>=nextBluetooth;
            }
            if(hub)
            {
                try {fromHub=ghub.Collect(logi,out sleeping);}
                catch {fromHub=-1;sleeping=false;}
            }
            if(bt && !stopped)
            {
                try {fromBluetooth=BluetoothCollector.Collect(bluetooth);}
                catch {fromBluetooth=-1;}
            }
            lock(gate)
            {
                busy=false;
                if(gamingNow!=gaming || paused) continue;
                if(hub)
                {
                    if(fromHub<0) nextHub=now+SensorUtil.Backoff(failures++);
                    else {failures=0;nextHub=now+(gaming?30000:15750);}
                }
                if(bt) nextBluetooth=now+15750;
                Complete(now);
            }
        }
    }

    public void Dispose()
    {
        lock(gate){if(stopped) return;stopped=true;signal.Set();}
        if(worker==null || worker.Join(500)) signal.Dispose();
    }
}
