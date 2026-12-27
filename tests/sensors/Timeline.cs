using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Pulse;

internal static partial class Checks
{
    static void SharedSensors()
    {
        const long now=1_800_000_000_000;
        const int sensor=44,reading=44+264,stride=316;
        byte[] buffer=new byte[reading+stride*2];
        void U(int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset),value);
        void D(int offset,double value)=>BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(offset),value);
        void T(int offset,string value)=>Encoding.UTF8.GetBytes(value,buffer.AsSpan(offset));
        U(0,0x53695748);U(4,2);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(12),now/1000);
        U(20,sensor);U(24,264);U(28,1);U(32,reading);U(36,stride);U(40,2);
        T(sensor+8,"CPU [#0]: Example : DTS");
        U(reading,1);T(reading+12,"CPU Package");T(reading+268,"°C");D(reading+284,64.5);
        int flag=reading+stride;
        U(flag,8);T(flag+12,"Package/Ring Thermal Throttling");D(flag+284,1);
        bool Valid()=>HwInfoShared.Parse(buffer,now,out _,out _,out _);
        Check(HwInfoShared.Parse(buffer,now,out var stamp,out double temp,out var trip)&&temp==64.5&&trip&&stamp==now,
            "SM2 package DTS and hardware throttling from the same sensor and stamp");
        Check(!HwInfoShared.Parse(buffer,now+4100,out _,out _,out _)&&!HwInfoShared.Parse(buffer,now-150,out _,out _,out _),
            "SM2 rejects stale and future snapshots");
        Check(!HwInfoShared.Parse(buffer[..^1],now,out _,out _,out _),"SM2 rejects truncated reading");
        U(40,uint.MaxValue);Check(!Valid(),"SM2 count overflow rejected");U(40,2);
        U(32,sensor);Check(!Valid(),"SM2 region overlap rejected");U(32,reading);
        T(reading+268,"°F");Check(!Valid(),"SM2 Fahrenheit cannot trigger Celsius policy");T(reading+268,"°C");
        D(reading+284,double.NaN);Check(!Valid(),"SM2 nonfinite value rejected");D(reading+284,73);
        U(flag+4,1);Check(!Valid(),"SM2 rejects unrelated throttle flag");U(flag+4,0);
        D(flag+284,0.5);Check(!Valid(),"SM2 rejects malformed flag");D(flag+284,0);
        Check(HwInfoShared.Parse(buffer,now,out _,out _,out var cleared)&&!cleared,"SM2 normal operation");
    }
}

internal sealed partial class PresentListener
{
    // This overload exists only in SensorTests. It has no native trace session.
    PresentListener(bool replay)
    {
        if(!replay)throw new InvalidOperationException();
        sessionName="replay";callback=OnEvent;
        controller=new Thread(static ()=>{});controller.Start();controller.Join();
        running=true;
    }
    unsafe void Emit(int owner,ushort id,long time,ulong pointer,uint flags=0,uint status=0)
    {
        ulong* data=stackalloc ulong[2];
        data[0]=pointer;data[1]=flags;
        var r=new Record{pid=owner,tid=(uint)owner,time=time,provider=dxgi,id=id,length=16,data=(nint)data};
        OnEvent(ref r);
        r.id++;r.time++;r.length=4;data[0]=status;
        OnEvent(ref r);
    }
    unsafe void EmitDesktop(int owner,ushort id,long time,long number,int output=0,int timeout=0)
    {
        byte* data=stackalloc byte[36];
        new Span<byte>(data,36).Clear();
        *(long*)data=number;
        *(int*)(data+8)=output;
        *(int*)(data+28)=timeout;
        var r=new Record{pid=owner,tid=(uint)owner,time=time,provider=dwm,id=id,length=36,data=(nint)data};
        OnEvent(ref r);
    }
    internal static void TestTimelines(Action<bool,string> check)
    {
        using(var self=Process.GetCurrentProcess())
            check(CurrentSession()==self.SessionId,"Present owner and compositor filter use the process login session");
        using(var player=new PresentListener(true))
        {
            long tick=Stopwatch.GetTimestamp(),clock=Stopwatch.Frequency;
            player.SetPresenters(200,20,[201],[200,201],[21],[20,21]);
            player.SampleFast(200,20,10,4,out _);
            player.since=player.videoSince=tick-3*clock;
            for(int i=59;i>=0;i--)player.Emit(201,42,tick-clock*i/60,990);
            player.SampleFast(200,20,10,4,out var watching);
            check(watching.FrameCount==59&&watching.PresenterPid==201&&watching.MediaPresenterPid==201&&
                watching.MediaChain>0&&watching.MediaChain!=watching.DominantSwapChain&&Math.Abs(watching.MediaFps-60)<.05,
                "focused media has separate foreground and playback timelines");
            player.SetPresenters(300,30,[],[200,201],[],[20,21]);
            player.SampleFast(300,30,11,5,out var other);
            check(other.FrameCount==0&&other.ForegroundFrames==0&&other.MediaChain==watching.MediaChain&&
                Math.Abs(other.MediaFps-60)<.05&&other.Evidence==EvForegroundChanged,
                "switching to another app retains independent video but never imports old foreground frames");
            player.SetPresenters(200,20,[201],[200,201],[21],[20,21]);
            player.SampleFast(200,20,12,6,out var returned);
            check(returned.FrameCount==0&&returned.MediaChain==watching.MediaChain&&Math.Abs(returned.MediaFps-60)<.05,
                "returning to playback keeps media continuity but the foreground must establish a fresh baseline");
            player.SetPresenters(200,20,[201],[200,201],[22],[20,22]);
            player.SampleFast(200,20,12,6,out var newGpu);
            check(newGpu.FrameCount==0&&double.IsNaN(newGpu.MediaFps)&&newGpu.MediaChain==0,
                "recycled GPU helper drops both timelines even when window owner has not changed");
        }
        using var listener=new PresentListener(true);
        listener.SetPresenters(12,100,[13],[51],[130],[510]);
        listener.SampleFast(12,100,1,0,out _);
        long end=Stopwatch.GetTimestamp(),freq=Stopwatch.Frequency;
        listener.since=listener.videoSince=end-3*freq;
        const ulong same=0x0000000800001000;
        for(int i=119;i>=0;--i)
        {
            var time=end-freq*i/120;
            listener.Emit(13,42,time,same);
            if(i%4==0)listener.Emit(51,55,time,same);
            listener.Emit(12,42,time,same,1);  // DXGI_PRESENT_TEST
            listener.Emit(12,42,time,same,0,1);
            listener.Emit(999,42,time,same);
        }
        listener.SampleFast(12,100,1,0,out var split);
        check(split.PresenterPid==13&&split.FrameCount==119&&Math.Abs(split.Fps-120)<0.05,
            "foreground GPU process admitted, tests, failures and strangers excluded");
        check(split.MediaPresenterPid==51&&Math.Abs(split.MediaFps-30)<0.05&&Math.Abs(split.MediaP99-33.333)<0.02,
            "MPO pairs produce an independent background timeline with the same pointer");
        check(split.MediaChain!=split.DominantSwapChain,"separate swap-chain identity across process boundary");
        for(int i=0;i<8;i++)listener.SampleFast(12,100,1,0,out _);
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<200;i++)listener.SampleFast(12,100,1,0,out _);
        long total=GC.GetAllocatedBytesForCurrentThread()-allocated;
        check(total==0,"frame sampler, 200 synthetic dual-stream ticks: "+total+" B");
        listener.SetPresenters(12,100,[13,14],[51,60],[130,140],[510,600]);
        listener.SampleFast(12,100,1,0,out var joined);
        check(joined.DominantSwapChain==split.DominantSwapChain&&joined.FrameCount==119&&joined.MediaChain==split.MediaChain,
            "adding auxiliary presenters keeps both active swap chains");
        listener.SetPresenters(12,100,[13],[51],[130],[510]);
        listener.SampleFast(12,100,1,0,out var departed);
        check(departed.DominantSwapChain==split.DominantSwapChain&&departed.FrameCount==119&&departed.MediaChain==split.MediaChain,
            "removing inactive presenters preserves the stable learning timeline");
        listener.SetPresenters(12,100,[13],[51],[130],[511]);
        listener.SampleFast(12,100,1,0,out var recycled);
        check(double.IsNaN(recycled.MediaFps)&&recycled.FrameCount==119,"reused background PID cannot inherit prior video history");
        listener.SetPresenters(12,100,[13],[],[130]);
        listener.SampleFast(12,100,1,0,out var quiet);
        check(double.IsNaN(quiet.MediaFps)&&quiet.MediaPresenterPid==0&&quiet.PresenterPid==13&&quiet.FrameCount==119,
            "stopping media preserves front application's pacing history");
        allocated=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<200;i++)listener.SampleFast(12,100,1,0,out _);
        total=GC.GetAllocatedBytesForCurrentThread()-allocated;
        check(total==0,"frame sampler, 200 synthetic foreground ticks: "+total+" B");
        listener.SetPresenters(12,100,[13],[],[131]);
        listener.SampleFast(12,100,1,0,out var reborn);
        for(int i=119;i>=0;i--)listener.Emit(13,42,end-freq*i/120,same);
        listener.SampleFast(12,100,1,0,out var delayed);
        check(reborn.FrameCount==0&&delayed.FrameCount==0,"auxiliary PID reuse rejects delayed events of previous process");
        listener.desktopPid=716;
        for(int i=59;i>=0;i--)
        {
            listener.EmitDesktop(716,451,end-freq*i/60,1000-i);
            listener.EmitDesktop(716,451,end-freq*i/60+2,1000-i);
            listener.EmitDesktop(915,451,end-freq*i/60,1500-i);
        }
        check(listener.DesktopIds==60&&Math.Abs(listener.DesktopRate()-60)<0.05,"DWM CurrentFrameId fallback counts unique frames of the desktop process only");
        for(int i=119;i>=0;i--)
        {
            listener.EmitDesktop(716,202,end-freq*i/120,1000-i,260);
            listener.EmitDesktop(716,202,end-freq*i/120+2,1000-i,260);
            listener.EmitDesktop(716,202,end-freq*i/120,1300-i,150,1);
            if(i%4==0)listener.EmitDesktop(716,202,end-freq*i/120,1200-i,150);
        }
        check(listener.DesktopRetired==150&&Math.Abs(listener.DesktopRate()-120)<0.05,"independent DWM output ids, no duplicate, timed-out or combined counts");
        listener.lossUntil=end+5*freq;
        check(double.IsNaN(listener.DesktopRate()),"DWM measurements withheld on event loss");
        listener.SetPresenters(12,200,[],[]);
        listener.SampleFast(12,200,2,0,out var reused);
        check(reused.PresenterPid==0&&reused.FrameCount==0&&double.IsNaN(reused.Fps),"PID reuse drops old frames");
    }
}
