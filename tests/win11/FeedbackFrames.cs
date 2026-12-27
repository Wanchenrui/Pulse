using System.Diagnostics;

namespace Pulse;

// Only compiled into the offline regression tool. No trace session, native
// windows, scheduling, playback, or synthetic input to the user's desktop.
internal sealed partial class PresentListener
{
    internal PresentListener(StutterHistory.FrameTrace trace)
    {
        sessionName="offline";callback=OnEvent;Feedback=trace;
        controller=new Thread(static ()=>{});
        controller.Start();controller.Join();
        running=true;
    }
    internal void StartReplay(long qpc)
    {
        SetPresenters(100,200,[],[100],[],[200]);
        SampleFast(100,200,1,0,out _);
        since=videoSince=qpc;
    }
    internal unsafe void ReplayEvent(long qpc,ulong pointer=10,uint flags=0,uint result=0)
    {
        ulong* bytes=stackalloc ulong[2];
        bytes[0]=pointer;bytes[1]=flags;
        var rec=new Record{pid=100,tid=3,time=qpc-1,provider=dxgi,id=42,length=16,data=(nint)bytes};
        OnEvent(ref rec);
        bytes[0]=result;rec.length=4;rec.id=43;rec.time=qpc;
        OnEvent(ref rec);
    }
    internal ulong Key(int pid,ulong pointer)=>chainIds[(pid,pointer)];
    internal void Submit(int pid,ulong pointer,long time)=>RecordPresent(false,pid,pointer,time);
}

internal sealed partial class StutterHistory
{
    internal (Gap Media,Gap Front) Measured=>(peakMedia,peakForeground);
}

internal static partial class Regression
{
    static void FeedbackChecks()
    {
        const string group="反馈回看";
        long clock=Stopwatch.Frequency;
        long Ticks(double ms)=>(long)Math.Round(ms*clock/1000);
        static Sample Video(ulong video,ulong front)=>new()
        {
            VideoActive=true,MediaPresenterPid=100,MediaChain=video,FrameChain=front,
            ForegroundFrames=true,FrameCount=150,FrameEpoch=1,PresentPid=100
        };
        void Check(bool ok,string name,string details="")=>Test(group,name,ok,details);
        foreach(int fps in new[]{24,30,60})
        {
            var history=new StutterHistory();
            var trace=history.Connect();
            using var player=new PresentListener(trace);
            long end=Stopwatch.GetTimestamp()-Ticks(30),now=Environment.TickCount64;
            long resume=end-Ticks(700),pause=resume-Ticks(1150.8);
            player.StartReplay(end-Ticks(8000));
            for(int i=4*fps;i>=0;i--)player.ReplayEvent(pause-i*clock/fps);
            player.ReplayEvent(pause+Ticks(200),flags:1); // DXGI_PRESENT_TEST
            player.ReplayEvent(pause+Ticks(600),result:1); // failed Present
            player.ReplayEvent(pause+Ticks(750),pointer:99); // unrelated chain
            for(int i=0;i<=fps*.7;i++)player.ReplayEvent(resume+i*clock/fps);
            player.SampleFast(100,200,1,0,out var snap);
            var s=Video(snap.MediaChain,snap.DominantSwapChain);
            s.MediaP99=snap.MediaP99;s.P99=snap.P99;
            for(int i=5;i>=0;i--)history.Observe(s,now-i*1000,null);
            string report=string.Join(" ",history.Describe(now));
            var replay=history.Clip(now);
            Check(replay?.MediaGap is [11508, >=690 and <=770]&&replay.ForegroundGap is [11508, >=690 and <=770],
                $"逐秒回看保留 {fps} FPS 同源间隔精度和相对时刻");
            var (m,f)=history.Measured;
            Check(m.InWindow(now)&&f.InWindow(now)&&Math.Abs(m.DurationMs-1150.8)<.001&&
                Math.Abs(f.DurationMs-1150.8)<.001&&Math.Abs(now-m.EndMs-730)<40&&
                (fps<60||snap.MediaP99<18)&&snap.MediaChain!=snap.DominantSwapChain&&
                report.Contains("正常暂停")&&report.Contains("1150.8 ms"),
                $"真实配对统计例程回放 {fps} FPS",$"P99 {snap.MediaP99:F1} ms，最长 {m.DurationMs:F1} ms，反馈前 {now-m.EndMs:F1} ms 结束");
        }

        long tick=Environment.TickCount64,origin=Stopwatch.GetTimestamp();
        long At(double ms)=>origin+Ticks(ms);
        var separate=new StutterHistory();
        var raw=separate.Connect();
        using(var listener=new PresentListener(raw))
        {
            listener.Submit(100,1,At(-1900));listener.Submit(100,1,At(-1880));
            listener.Submit(101,1,At(-840));listener.Submit(101,1,At(-803));
            listener.Submit(101,2,At(-400));listener.Submit(101,2,At(-353));
            ulong a=listener.Key(100,1),b=listener.Key(101,1),c=listener.Key(101,2);
            var before=Video(a,a);
            var after=Video(b,c);
            after.MediaPresenterPid=after.PresentPid=101;
            separate.Observe(before,tick-2000,null);
            separate.Observe(after,tick-1000,null);
            separate.Observe(after,tick,null);
            separate.Describe(tick);
            Check(a!=b&&b!=c&&eq(separate.Measured.Media.DurationMs,37)&&eq(separate.Measured.Front.DurationMs,47),
                "跨进程相同指针与同进程不同交换链均不拼接");
        }

        StutterHistory History(out StutterHistory.FrameTrace events)
        {
            var history=new StutterHistory();
            events=history.Connect();
            return history;
        }
        var visible=Video(1,2);
        var clip=History(out var points);
        for(int i=15;i>=0;i--)clip.Observe(visible,tick-i*1000,null);
        points.Append(1,At(-15900));points.Append(1,At(-14700));
        points.Append(1,At(-14670));points.Append(1,At(-14620));
        points.Append(1,At(-13520));points.Append(1,At(-13300));
        points.Append(2,At(-200));points.Append(2,At(-180));points.Append(2,At(500));
        clip.Describe(tick);
        Check(eq(clip.Measured.Media.DurationMs,1100)&&eq(clip.Measured.Front.DurationMs,20)&&
            clip.Measured.Media.Note(tick).Contains("边界"),"只纳入两个端点都在反馈前 15 秒内的间隔");

        var fresh=History(out points);
        fresh.Observe(visible,tick-2000,null);
        fresh.Observe(visible,tick-1000,null);
        points.Append(1,At(-1230));points.Append(1,At(-80));
        points.Append(2,At(-1900));points.Append(2,At(-1880));
        fresh.Describe(tick);
        Check(eq(fresh.Measured.Media.DurationMs,1150)&&eq(fresh.Measured.Front.DurationMs,20)&&
            fresh.Measured.Front.Note(tick).Contains("可能暂停"),
            "采样间按键可见最新完整提交，静止墙钟时间不会虚构第二次提交");

        var resumed=History(out points);
        resumed.Observe(visible,tick-2000,null);
        var waiting=Video(0,0);
        waiting.ForegroundFrames=false;
        resumed.Observe(waiting,tick-1000,null);
        resumed.Observe(visible,tick,null);
        points.Append(1,At(-1540));points.Append(1,At(-390));
        resumed.Describe(tick);
        Check(eq(resumed.Measured.Media.DurationMs,1150),
            "短时帧率估计中断仍能从同一播放链核实两次成功提交");

        var switched=History(out points);
        switched.Observe(visible,tick-2000,null);
        switched.Observe(Video(3,4),tick-1000,null);
        switched.Observe(visible,tick,null);
        points.Append(1,At(-1720));points.Append(1,At(-440));
        switched.Describe(tick);
        Check(!switched.Measured.Media.InWindow(tick),"主链切出再切回也不计算跨链间隔");

        var unordered=History(out points);
        unordered.Observe(visible,tick-1000,null);
        points.Append(1,At(-740));points.Append(1,At(-870));points.Append(1,At(-100));
        unordered.Describe(tick);
        Check(!unordered.Measured.Media.InWindow(tick)&&unordered.Measured.Media.Note(tick).Contains("乱序"),
            "乱序提交不推断时长");

        var interrupted=History(out points);
        interrupted.Observe(visible,tick-4800,null);interrupted.Observe(visible,tick-500,null);
        points.Append(1,At(-4610));points.Append(1,At(-480));
        interrupted.Describe(tick);
        Check(!interrupted.Measured.Media.InWindow(tick)&&interrupted.Measured.Media.Note(tick).Contains("中断"),
            "两个采样片段之间不跨接");
        var lost=History(out points);
        lost.Observe(visible,tick-1000,null);lost.Observe(visible,tick,null);
        points.Append(1,At(-1500));points.Append(1,At(-300));points.Lose(At(-10));
        lost.Describe(tick);
        Check(lost.Clip(tick) is {MediaGap.Length:0} missing && missing.MediaNote.Contains("丢失"),
            "逐秒回看不将 ETW 事件缺失显示为长帧");
        Check(!lost.Measured.Media.InWindow(tick)&&lost.Measured.Media.Note(tick).Contains("事件丢失"),
            "迟到的 ETW 丢失标记撤销长间隔结论");
        var unknown=History(out points);
        unknown.Observe(visible,tick-1000,null,true);unknown.Observe(visible,tick,null,true);
        points.Append(1,At(-1500));points.Append(1,At(-300));
        unknown.Describe(tick);
        Check(unknown.Clip(tick) is {MediaGap.Length:0} unclear && unclear.MediaNote.Contains("归属"),
            "逐秒回看不将未归属的帧显示为视频长帧");
        Check(!unknown.Measured.Media.InWindow(tick)&&unknown.Measured.Media.Note(tick).Contains("归属不明"),
            "播放归属不明时不给出间隔");
        var locked=History(out points);
        locked.Observe(visible,tick-2000,null);
        points.Append(1,At(-1900));points.Append(1,At(-1700));
        locked.Observe(new(){Locked=true},tick-1000,null);
        locked.Observe(visible,tick-500,null);
        points.Append(1,At(-300));locked.Describe(tick);
        Check(!locked.Measured.Media.InWindow(tick),"锁屏解除后不读取旧提交");
        var reset=History(out points);
        reset.Observe(visible,tick-1000,null);
        points.Append(1,At(-1400));points.Append(1,At(-230));points.Clear();
        points.Append(1,At(-800));points.Append(1,At(-300));reset.Describe(tick);
        Check(!reset.Measured.Media.InWindow(tick),"监听重连丢弃之前的记录和迟到事件");
        var busy=History(out points);
        for(int i=15;i>=0;i--)busy.Observe(visible,tick-i*1000,null);
        long bytes=GC.GetAllocatedBytesForCurrentThread();
        for(int i=9000;i>0;i--)points.Append(1,At(-i));
        bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
        long begin=Stopwatch.GetTimestamp();
        busy.Describe(tick);
        double elapsed=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        Check(bytes==0&&busy.Measured.Media.InWindow(tick)&&eq(busy.Measured.Media.DurationMs,1)&&
            busy.Measured.Media.Note(tick).Contains("截短"),"有界缓冲覆盖后仍可核对后段并标明范围",
            $"9000 条入环分配 {bytes} B，按键扫描 {elapsed:F3} ms");
    }
}
