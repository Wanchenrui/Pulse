#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Pulse;

// Owner is the hardware thread. An empty sample is never treated as proof of idle hardware.
internal readonly record struct VisibleSurface(int Pid, nint Monitor, nint Hwnd, bool Fullscreen);
internal sealed record GpuActivity(int[] Decode, int[] Encode, int[] Compute, int[] Render,
                                   double DecodePct, double EncodePct, long Stamp)
{
    internal static readonly GpuActivity Empty = new([],[],[],[],double.NaN,double.NaN,0);
}

/// <summary>
/// One documented GPU Engine counter query for the desktop. Match a PID only when the
/// instance actually ran during the last period. This never opens app/driver handles.
/// GPU Process Memory, per-packet network tracing and command-line scans aren't required.
/// </summary>
internal sealed unsafe partial class ActivityCollector : IDisposable
{
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhOpenQueryW(nint source,nuint id,out nint query);
    [DllImport("pdh.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] static extern uint PdhAddEnglishCounterW(nint query,string path,nuint id,out nint handle);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh.dll", ExactSpelling=true)] static extern uint PdhGetFormattedCounterArrayW(nint counter,int format,ref int size,out int count,void* result);
    [StructLayout(LayoutKind.Sequential)] struct Item {public char* Name; public uint Status; public double Value;}
    const uint MoreData=0x800007D2;
    const int Limit=2*1024*1024;
    nint query, engine;
    byte* block;
    int capacity, errors;
    long next, lastCollect;
    bool warm;
    GpuActivity recent=GpuActivity.Empty;
    readonly List<int> dec=new(8),enc=new(8),comp=new(8),render=new(32);
    internal enum Work:byte { Other, Render, Decode, Encode, Compute }
    internal static Work Parse(ReadOnlySpan<char> name, out int pid)
    {
        pid=0;
        if(!name.StartsWith("pid_",StringComparison.OrdinalIgnoreCase))return Work.Other;
        int n=name[4..].IndexOf('_');
        if(n is <1 or >10 || !int.TryParse(name.Slice(4,n),NumberStyles.None,CultureInfo.InvariantCulture,out pid) || pid<=0)
            return Work.Other;
        int k=name.IndexOf("_engtype_",StringComparison.OrdinalIgnoreCase);
        if(k<0)return Work.Other;
        name=name[(k+9)..];
        if(name.Equals("VideoDecode",StringComparison.OrdinalIgnoreCase))return Work.Decode;
        if(name.Equals("VideoEncode",StringComparison.OrdinalIgnoreCase))return Work.Encode;
        if(name.StartsWith("Compute",StringComparison.OrdinalIgnoreCase)||name.Equals("CUDA",StringComparison.OrdinalIgnoreCase))return Work.Compute;
        if(name.Equals("3D",StringComparison.OrdinalIgnoreCase)||name.Equals("VideoProcessing",StringComparison.OrdinalIgnoreCase))return Work.Render;
        return Work.Other;
    }
    static void Add(List<int> items,int pid)
    {
        if(items.Count<128&&!items.Contains(pid))items.Add(pid);
    }
    static int[] Freeze(List<int> list,int[] last)
    {
        if(list.Count==0)return [];
        list.Sort();
        return CollectionsMarshal.AsSpan(list).SequenceEqual(last)?last:list.ToArray();
    }
    GpuActivity Miss(long now)
    {
        if(++errors>=3){Dispose();next=now+30000;}
        return recent=GpuActivity.Empty;
    }
    void Count(Work kind,int pid,double value,ref double decoder,ref double encoder)
    {
        switch(kind)
        {
            case Work.Decode: decoder+=value;Add(dec,pid); break;
            case Work.Encode: encoder+=value;Add(enc,pid);break;
            case Work.Compute: if(value>=1)Add(comp,pid); break;
            case Work.Render: if(value>=0.08)Add(render,pid);break;
        }
    }
    GpuActivity Finish(long now,double decoder,double encoder)
    {
        errors=0;
        return recent=new(Freeze(dec,recent.Decode),Freeze(enc,recent.Encode),Freeze(comp,recent.Compute),
                          Freeze(render,recent.Render),Math.Min(100,decoder),Math.Min(100,encoder),now);
    }
    internal GpuActivity Read(long now)
    {
        if(now<next)return recent.Stamp>0&&now-recent.Stamp is >=0 and <=3000?recent:GpuActivity.Empty;
        next=now+850;
        if(block==null)
        {
            capacity=192*1024;
            block=(byte*)NativeMemory.Alloc((nuint)capacity);
        }
        if(!preferPdh)
        {
            if(TryEngines(now,out var direct))return direct;
            // On an unsupported provider, stop the raw query before opening PDH.
            // Do not carry rates across the two sources or retry at every tick.
            CloseEngines();
            preferPdh=true;
        }
        if(query==0)
        {
            if(PdhOpenQueryW(0,0,out query)!=0||query==0||
               PdhAddEnglishCounterW(query,@"\GPU Engine(*)\Utilization Percentage",0,out engine)!=0||engine==0)
            {Dispose();next=now+30000;return GpuActivity.Empty;}
        }
        if(PdhCollectQueryData(query)!=0)return Miss(now);
        long interval=now-lastCollect;lastCollect=now;
        if(!warm||interval>4500||interval<200){warm=true;return recent=GpuActivity.Empty;}
        int n=capacity;
        uint status=PdhGetFormattedCounterArrayW(engine,0x8200,ref n,out int count,block);
        if(status==MoreData&&n>capacity&&n<=Limit)
        {
            capacity=Math.Min(Limit,n+32768);
            block=(byte*)NativeMemory.Realloc(block,(nuint)capacity);
            n=capacity;
            status=PdhGetFormattedCounterArrayW(engine,0x8200,ref n,out count,block);
        }
        if(status!=0||n<sizeof(Item)||n>capacity||count<=0||count>n/sizeof(Item))return Miss(now);
        dec.Clear();enc.Clear();comp.Clear();render.Clear();
        double decoder=0,encoder=0;
        bool valid=false;
        var data=(Item*)block;
        for(int i=0;i<count;i++)
        {
            var item=data[i];
            if(item.Status>1||!double.IsFinite(item.Value)||item.Value is <0 or >120||
               (byte*)item.Name<block+count*sizeof(Item)||(byte*)item.Name>block+n-2)continue;
            valid=true;
            if(item.Value<0.01)continue;
            var src=new ReadOnlySpan<char>(item.Name,Math.Min(300,(int)((block+n-(byte*)item.Name)/2)));
            int end=src.IndexOf('\0');
            if(end<0)continue;
            Count(Parse(src[..end],out int pid),pid,item.Value,ref decoder,ref encoder);
        }
        if(!valid)return Miss(now);
        return Finish(now,decoder,encoder);
    }
    public void Dispose()
    {
        CloseEngines();
        if(query!=0)PdhCloseQuery(query);
        query=engine=0;warm=false;lastCollect=0;errors=0;next=0;
        NativeMemory.Free(block);block=null;capacity=0;recent=GpuActivity.Empty;
    }
}

/// <summary>Enumerate visible top-level surfaces without reading titles, pixels or user input.</summary>
internal sealed unsafe class DesktopSurfaces
{
    [StructLayout(LayoutKind.Sequential)] struct Rect {public int L,T,R,B;}
    [StructLayout(LayoutKind.Sequential)] struct Area {public int Size;public Rect Bounds,Work;public int Flags;}
    delegate bool Callback(nint hwnd, nint state);
    delegate bool MonitorCallback(nint monitor,nint dc,ref Rect region,nint state);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc,nint clip,MonitorCallback cb,nint state);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback cb,nint state);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd,out int pid);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd,uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor,ref Area info);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd,uint attribute,out int value,uint length);
    readonly List<VisibleSurface> current=new(32);
    readonly List<(nint id,Rect bounds)> monitors=new(4);
    readonly MonitorCallback monitorCallback;
    readonly Callback callback;
    nint shell;
    VisibleSurface[] last=[];
    internal DesktopSurfaces(){callback=Visit;monitorCallback=AddMonitor;}
    bool AddMonitor(nint monitor,nint dc,ref Rect region,nint state)
    {
        if(monitors.Count<64&&monitor!=0&&region.R>region.L&&region.B>region.T)
            monitors.Add((monitor,region));
        return true;
    }
    // Ignore maximized-window resize borders that bleed into a neighboring
    // display. Keep meaningful intersections even with a rotated/negative origin.
    internal static bool Covers(int left,int top,int right,int bottom,int l,int t,int r,int b)=>
        (long)Math.Min(right,r)-Math.Max(left,l)>=48&&(long)Math.Min(bottom,b)-Math.Max(top,t)>=36;
    bool Visit(nint hwnd,nint unused)
    {
        try
        {
            if(current.Count>=192)return false;
            if(hwnd==shell||!IsWindowVisible(hwnd)||IsIconic(hwnd)||GetWindowThreadProcessId(hwnd,out int pid)==0||
               pid<=0||pid==Environment.ProcessId||!GetWindowRect(hwnd,out var r)||r.R-r.L<100||r.B-r.T<70)return true;
            if(DwmGetWindowAttribute(hwnd,14,out int cloaked,4)==0&&cloaked!=0)return true;
            if(monitors.Count>0)
            {
                foreach(var display in monitors)
                {
                    var b=display.bounds;
                    if(!Covers(r.L,r.T,r.R,r.B,b.L,b.T,b.R,b.B))continue;
                    current.Add(new(pid,display.id,hwnd,r.L<=b.L&&r.T<=b.T&&r.R>=b.R&&r.B>=b.B));
                    if(current.Count>=192)return false;
                }
            }
            else
            {
                nint mon=MonitorFromWindow(hwnd,0);
                if(mon==0)return true;
                Area m=new(){Size=sizeof(Area)};
                bool full=GetMonitorInfoW(mon,ref m)&&r.L<=m.Bounds.L&&r.T<=m.Bounds.T&&r.R>=m.Bounds.R&&r.B>=m.Bounds.B;
                current.Add(new(pid,mon,hwnd,full));
            }
        }
        catch { } // Never unwind a native callback.
        return true;
    }
    internal VisibleSurface[] Read()
    {
        current.Clear();shell=GetShellWindow();
        monitors.Clear();
        if(!EnumDisplayMonitors(0,0,monitorCallback,0))monitors.Clear();
        if(!EnumWindows(callback,0)&&current.Count<192)return [];
        if(!CollectionsMarshal.AsSpan(current).SequenceEqual(last))last=current.ToArray();
        return last;
    }
}
