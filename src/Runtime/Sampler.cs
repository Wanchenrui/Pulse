using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

static unsafe partial class App
{
    static ForegroundHook foreground;
    static bool daemonElevated;
    internal static bool DaemonElevated=>daemonElevated;
    static long FastTicks,FastAlloc,FastSteadyAlloc,FastLate;
    static double FastP99,FastPeak;
    static readonly SeqPlane<FastTiming> timingReport=new();
    static volatile string frameState="等待前台程序";
    static volatile float displayHz=float.NaN;
    sealed record PresenterSet(int Owner,long Birth,int[] Foreground,int[] Media,long[] MainBirths,long[] MediaBirths);
    static volatile PresenterSet presenters=new(0,0,[],[],[],[]);
    static long detectedGlitches;
    static int dwmOwner;
    static uint dwmResult,etwEventLoss,etwBufferLoss;
    static long dwmFrames,dwmIds,dwmRejected;
    static FrameEvidence latestEvidence;
    static long timingSamples,timingValid,timingDelayed,lastGroupQpc;
    static double lastPresentAge=-1;
    static volatile bool audioEvents;
    static readonly AutoResetEvent fastWake=new(false);
    static readonly BlockingCollection<(Sample value,long tick)> records=new(32);

    static void OnForeground(ForegroundPlane plane)=>fastWake.Set();
    static void WriteBlocks(PresentListener frames)
    {
        while(frames.TryDequeueBlock(out var pb))
        {
            var fb=new FrameBlock{
                BlockId=pb.BlockId,StartQpc=pb.StartQpc,EndQpc=pb.EndQpc,
                ForegroundEpoch=pb.ForegroundEpoch,LeaseEpoch=pb.LeaseEpoch,SwapChain=pb.SwapChain,
                Birth=pb.Birth,Pid=pb.Pid,FrameCount=pb.FrameCount,Exceedances=pb.Exceedances,
                Slowest1PctMeanMs=pb.Slowest1PctMeanMs,PhiBlock=pb.PhiBlock,
                Evidence=(FrameEvidence)pb.Evidence
            };
            Bus.PublishFrameBlock(in fb);
        }
    }
    static readonly SeqPlane<FastTelemetryPlane> corePlane=new();
    static readonly AutoResetEvent coreWake=new(false);
    static long coreReads,coreAlloc,coreAge,corePeakAge;
    static double coreP99,corePeak;

    // The OS per-processor query may itself block for many milliseconds. Do not
    // run it on the input/frame path. Idle desktops need fewer reads than a
    // live CPU lease. The 1 Hz dashboard uses its own full-interval averages.
    static void CoreLoop()
    {
        try
        {
            var probe=new FastCoreSampler();
            var percentile=new P2Quantile(.99);
            while(!Ending)
            {
                if(Locked||Off){coreWake.WaitOne(1500);continue;}
                long begin=Stopwatch.GetTimestamp(),allocated=GC.GetAllocatedBytesForCurrentThread();
                FastTelemetryPlane sample=default;
                bool valid=probe.SampleInto(ref sample);
                long at=Stopwatch.GetTimestamp();
                double ms=Stopwatch.GetElapsedTime(begin,at).TotalMilliseconds;
                if(valid&&ms<=500)
                {
                    sample.CoreSampleQpc=begin;
                    corePlane.Publish(in sample);
                }
                coreReads++;
                if(coreReads>10)coreAlloc+=GC.GetAllocatedBytesForCurrentThread()-allocated;
                corePeak=Math.Max(corePeak,ms);percentile.Observe(ms);coreP99=percentile.Value;
                var s=Latest;
                int period=!valid||s.Leases>0||s.GovernorActive||s.SpilloverActive?100:
                    s.GameForeground||s.PCore>=55||s.Cpu>=50||s.WorkerCores>=1?245:490;
                coreWake.WaitOne(Math.Clamp(period-(int)ms,30,period));
            }
        }
        catch(Exception e){Error("核心负载",e);}
    }

    static void FastLoop()
    {
        try
        {
            var p99=new P2Quantile(.99);
            using var frames=new PresentListener{Feedback=recentActivity.Connect()};
            var latency=Testing?new double[36000]:null;
            var gaps=Testing?new double[36000]:null;
            var phases=Testing?new (long focus,long frames,long cpu,long publish,long bytes)[36000]:null;
            ulong generation=0;
            ForegroundPlane published=default;
            long previous=0,oldSequence=0,next=0,period=Stopwatch.Frequency/10;
            bool previousIdle=false;
            FastTiming timing=default;
            while(!Ending)
            {
                bool idle=Locked||Off;
                if(idle)
                {
                    if(!previousIdle){frames.Suspend();wake.Set();coreWake.Set();}
                    previousIdle=true;
                    fastWake.WaitOne(15000);continue;
                }
                if(previousIdle){previous=next=0;previousIdle=false;coreWake.Set();}
                long start=Stopwatch.GetTimestamp(),before=GC.GetAllocatedBytesForCurrentThread();
                double gap=previous>0?Stopwatch.GetElapsedTime(previous,start).TotalMilliseconds:0;
                if(gap>=150)FastLate++;
                bool stable=foreground.Reconcile(true);
                bool has=Bus.Plane3Foreground.TryRead(out var fg,out var sequence)&&stable&&fg.ForegroundEpoch==Bus.CurrentForegroundEpoch;
                int pid=has?fg.Pid:0;
                long birth=has?fg.ProcessBirth:0;
                ulong epoch=has?fg.ForegroundEpoch:Bus.CurrentForegroundEpoch;
                bool switched=epoch!=published.ForegroundEpoch;
                if(has&&sequence!=oldSequence)
                {
                    bool notify=ForegroundHook.VisibilityChanged(in published,in fg);
                    Link.Shared.Publish(SharedTelemetry.Focus,in fg);
                    published=fg;oldSequence=sequence;
                    if(notify)Link.Focus();
                }
                long resolved=Stopwatch.GetTimestamp();
                var owners=presenters;
                if(owners.Owner==pid)frames.SetPresenters(owners.Owner,owners.Birth,owners.Foreground,owners.Media,owners.MainBirths,owners.MediaBirths);
                else if(pid>0&&owners.Media.Length!=0&&start-Volatile.Read(ref lastGroupQpc)<period*18)
                    frames.SetPresenters(pid,birth,[],owners.Media,[],owners.MediaBirths);
                else frames.SetPresenters(0,0,[]);
                frames.SampleFast(pid,birth,epoch,Bus.CurrentLeaseEpoch,out var snap);
                long framed=Stopwatch.GetTimestamp();
                frameState=frames.State;
                lastPresentAge=snap.LastPresentQpc>0?Math.Max(0,Stopwatch.GetElapsedTime(snap.LastPresentQpc).TotalMilliseconds):-1;
                if(snap.ForegroundFrames!=0&&snap.FrameCount>=10&&snap.Fps>=18)
                {
                    timingSamples++;
                    if(snap.Evidence==(byte)FrameEvidence.Valid)timingValid++;
                    if(snap.Evidence==(byte)FrameEvidence.DeliveryDelayed)timingDelayed++;
                }
                dwmOwner=frames.DesktopOwner;dwmResult=frames.DesktopResult;
                dwmFrames=Volatile.Read(ref frames.DesktopRetired);dwmIds=Volatile.Read(ref frames.DesktopIds);
                dwmRejected=Volatile.Read(ref frames.DesktopRejected);
                etwEventLoss=frames.EventsLost;etwBufferLoss=frames.BuffersLost;latestEvidence=(FrameEvidence)snap.Evidence;
                audioEvents=frames.AudioAvailable;Volatile.Write(ref detectedGlitches,Volatile.Read(ref frames.Glitches));
                WriteBlocks(frames);
                long captured=Stopwatch.GetTimestamp();
                bool currentCore=corePlane.TryRead(out FastTelemetryPlane fast)&&fast.CoreSampleQpc!=0;
                long age=currentCore?(long)Stopwatch.GetElapsedTime(fast.CoreSampleQpc).TotalMilliseconds:-1;
                coreAge=age;
                if(age<0||age>750)
                {
                    currentCore=false;
                    fast=default;fast.CpuPct=fast.DpcPct=fast.PCorePct=fast.ECorePct=float.NaN;
                }
                else corePeakAge=Math.Max(corePeakAge,age);
                long took=Stopwatch.GetTimestamp();
                fast.Header=new(){
                    Generation=++generation,ForegroundEpoch=epoch,ForegroundPid=pid,ForegroundBirth=birth,
                    SampleQpc=start,PublishQpc=took,TopologyEpoch=OsCapabilities.Current.Topology.TopologyEpoch,
                    ValidMask=(snap.ForegroundFrames!=0?1u:0u)|(snap.FrameCount>=10?2u:0u)|(currentCore?4u:0u)
                };
                fast.PeakMHz=(float)Latest.CpuMHz;
                fast.Fps=(float)snap.Fps;fast.DesktopFps=(float)snap.DesktopFps;
                fast.Low1Pct=(float)snap.Low;fast.P50Ms=(float)snap.P50;
                fast.P95Ms=(float)snap.P95;fast.P99Ms=(float)snap.P99;fast.PhiStutter=(float)snap.PhiStutter;
                fast.Hz=displayHz;fast.PresenterPid=snap.PresenterPid;
                fast.MediaPresenterPid=snap.MediaPresenterPid;fast.MediaChain=snap.MediaChain;
                fast.MediaFps=(float)snap.MediaFps;fast.MediaP99=(float)snap.MediaP99;
                fast.FrameCount=snap.FrameCount;fast.Spikes=snap.Spikes;
                fast.Bins[0]=snap.Bin0;fast.Bins[1]=snap.Bin1;fast.Bins[2]=snap.Bin2;fast.Bins[3]=snap.Bin3;
                fast.Bins[4]=snap.Bin4;fast.Bins[5]=snap.Bin5;fast.Bins[6]=snap.Bin6;
                fast.LastPresentQpc=snap.LastPresentQpc;fast.LastArrivalQpc=snap.LastArrivalQpc;
                fast.DominantSwapChain=snap.DominantSwapChain;
                fast.ForegroundFrames=snap.ForegroundFrames;fast.IsLoadingScreen=snap.IsLoadingScreen;
                fast.Evidence=(FrameEvidence)snap.Evidence;
                Bus.Plane1Fast.Publish(in fast);
                Link.Shared.Publish(SharedTelemetry.Fast,in fast);
                wake.Set();
                long finish=Stopwatch.GetTimestamp();
                double ms=Stopwatch.GetElapsedTime(start,finish).TotalMilliseconds;
                timing.Observe(FastTicks+1,previous,start,resolved,framed,captured,took,finish,switched);
                previous=start;
                timingReport.Publish(in timing);
                long alloc=GC.GetAllocatedBytesForCurrentThread()-before;
                if(Testing&&FastTicks<latency.Length)
                {
                    latency[FastTicks]=ms;gaps[FastTicks]=gap;
                    phases[FastTicks]=(resolved-start,captured-resolved,took-captured,finish-took,alloc);
                }
                FastAlloc+=alloc;
                if(!switched&&FastTicks>20)FastSteadyAlloc+=alloc;
                FastTicks++;FastPeak=Math.Max(FastPeak,ms);p99.Observe(ms);FastP99=p99.Value;
                // Anchor the sampling period in QPC. Extra foreground wakeups do not
                // move the next deadline and slow ticks never cause a catch-up loop.
                long now=Stopwatch.GetTimestamp();
                if(next==0||now>=next+period)next=now+period;
                else if(next<=now+period/100)next+=period;
                fastWake.WaitOne((int)Math.Clamp((next-now)*1000/Stopwatch.Frequency,1,100));
            }
            if(Testing)
            {
                using var file=new StreamWriter(Path.Combine(Data,"fast.csv"));
                file.WriteLine("index,work_ms,interval_ms,focus_us,frames_us,core_us,publish_us,allocated");
                double us=1e6/Stopwatch.Frequency;
                for(int i=0;i<Math.Min(FastTicks,latency.Length);i++)
                {
                    var phase=phases[i];
                    file.WriteLine($"{i},{latency[i]:F5},{gaps[i]:F5},{phase.focus*us:F2},{phase.frames*us:F2},{phase.cpu*us:F2},{phase.publish*us:F2},{phase.bytes}");
                }
            }
        }
        catch(Exception ex){Error("快速采样",ex);Stop();}
    }

    // Only this worker owns the scheduler, process graph and all reversible lease objects.
    // It receives a fast notification every 100 ms and never blocks the next frame sample.
    static void Worker()
    {
        try
        {
            using var sensors=new SensorHub();
            using var engine=new BrainEngine(Data);
            engine.AttachBus(Bus,Channel);
            brain=engine;
            using var health=new WarningMonitor();
            var media=new MediaTracker();
            long nextFull=0;
            bool lastIdle=false;
            ulong epoch=0;
            while(!Ending)
            {
                try
                {
                    long t=Environment.TickCount64;
                    bool idle=Locked||Off;
                    bool transition=idle!=lastIdle;
                    lastIdle=idle;
                    var c=Config;
                    engine.Logging=c.Logging&&!Storage.Paused;
                    engine.FreshProcesses=false;
                    bool feedback=!commands.IsEmpty;
                    DrainCommands(engine);
                    bool good=Bus.Plane1Fast.TryRead(out var f)&&f.Header.Generation>0&&
                        f.Header.ForegroundEpoch==Bus.CurrentForegroundEpoch&&
                        Stopwatch.GetElapsedTime(f.Header.SampleQpc).TotalMilliseconds<=600;
                    if(epoch!=Bus.CurrentForegroundEpoch||transition)
                    {
                        epoch=Bus.CurrentForegroundEpoch;
                        engine.RetractSpilloverFast();
                    }
                    if(!idle)engine.FastTick(c.Brain);
                    bool full=t>=nextFull||transition||feedback;
                    if(!full&&nextFull-t<=220&&!idle)sensors.Prefetch();
                    if(full&&(good||idle||TickCount>0))
                    {
                        long start=Stopwatch.GetTimestamp(),cpu=Cpu(),alloc=GC.GetAllocatedBytesForCurrentThread();
                        bool known=Bus.Plane3Foreground.TryRead(out var fg)&&fg.ForegroundEpoch==epoch;
                        int pid=!idle&&known?fg.Pid:0;
                        long birth=!idle&&known?fg.ProcessBirth:0;
                        var s=new Sample{Time=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Locked=idle,
                            ForegroundPid=pid,Fullscreen=!idle&&known&&fg.IsFullscreen!=0,Evidence=FrameEvidence.Insufficient};
                        if(!idle&&good&&known&&f.Header.ForegroundPid==pid&&f.Header.ForegroundBirth==birth)
                            CopyFastToSample(in f,s);
                        if(!idle)s.Hz=displayHz=(float)Native.Refresh(true);
                        long t1=Stopwatch.GetTimestamp();
                        sensors.FullGpu=c.FullGpu;
                        var before=Latest;
                        try{sensors.Tick(s,before.GamePresent||before.Scene is "Competitive" or "HeavyGame",idle,c.Direct,c.Proxy);}
                        catch(Exception ex){Error("传感器",ex);s.Problem=ErrorText;}
                        long t2=Stopwatch.GetTimestamp();
                        health.Read(s);
                        s.ActivityReady=s.ActivityFresh(t);
                        s.AudioEventsAvailable=audioEvents;s.AudioGlitches=Volatile.Read(ref detectedGlitches);
                        s.AudioGlitch=audioEvents&&s.AudioGlitches>before.AudioGlitches&&!transition;
                        media.Resolve(s,engine.Book,t);
                        long t3=Stopwatch.GetTimestamp();
                        PublishSensorsPlane(s,epoch,pid,birth,t2,!idle);
                        if(Bus.Plane2Sensors.TryRead(out var slow))Link.Shared.Publish(SharedTelemetry.Sensors,in slow);
                        engine.Tick(s,c.Brain);
                        media.Finish(s,engine.Book,c,t);
                        recentActivity.Observe(s,t,Link.Hud,media.Unassigned);
                        // Publish only stable presenter ownership. A focus change clears the
                        // family immediately in FastLoop even if reconciliation is still in flight.
                        var old=presenters;
                        if(old.Owner!=pid||old.Birth!=birth||old.Foreground!=media.Presenters||old.Media!=media.Background||
                            old.MainBirths!=media.PresenterBirths||old.MediaBirths!=media.BackgroundBirths)
                            presenters=new(pid,birth,media.Presenters,media.Background,media.PresenterBirths,media.BackgroundBirths);
                        Volatile.Write(ref lastGroupQpc,Stopwatch.GetTimestamp());
                        if(Bus.Plane4Brain.TryRead(out var state))Link.Shared.Publish(SharedTelemetry.Brain,in state);
                        long t4=Stopwatch.GetTimestamp();
                        TickMs=Environment.TickCount64;
                        long use=Cpu()-cpu;TotalCpu+=use;PeakCpu=Math.Max(PeakCpu,use);
                        TotalAlloc+=GC.GetAllocatedBytesForCurrentThread()-alloc;
                        Events=health.Events;
                        s.PublisherTick=++TickCount;
                        Latest=s;
                        IdleHeap.Observe(s, hud:false);
                        Link.Shared.Record(TickCount,s);
                        Link.Sample();
                        if(!records.TryAdd((s,t)))ErrorText="记录队列繁忙，已跳过一个写入周期";
                        nextFull=idle?t+15000:transition||feedback||t-nextFull>=1000?t+1000:nextFull+1000;
                        if(Testing)
                        {
                            long end=Stopwatch.GetTimestamp();
                            Append("stages.csv",$"{TickCount},{t1-start},{t2-t1},{t3-t2},{t4-t3},{end-t4},{Stopwatch.Frequency},{use},{s.Time}\n",4194304);
                        }
                        if(Soak&&Uptime.Elapsed.TotalSeconds>=1810){Stop();break;}
                    }
                }
                catch(Exception e){Error("调度与采样",e);}
                wake.WaitOne((Locked||Off)?15000:250);
            }
        }
        catch(Exception e){Error("采集启动",e);Stop();}
        finally{brain=null;records.CompleteAdding();}
    }
    static void Recorder()
    {
        try
        {
            foreach(var pair in records.GetConsumingEnumerable())
            {
                try
                {
                    var s=pair.value;
                    long now=Environment.TickCount64;
                    if(Storage.Due(now)&&Storage.Refresh(now,RecordingSpace.Available(Data)))nextStatus=0;
                    bool recording=Config.Logging&&!Storage.Paused;
                    LastGame.Push(s,recording);
                    if(Storage.CanWriteStatus)Log(s,pair.tick);
                    LastGame.SaveIfIdle(s,recording);
                }
                catch(IOException e) when (RecordingSpace.Full(e))
                {
                    Storage.BackOff(Environment.TickCount64);
                    nextStatus=0;
                }
                catch(Exception e){Error("记录运行数据",e);}
            }
            LastGame.SaveIfIdle(Latest,Config.Logging&&!Storage.Paused,true);
            if(TickCount>0&&Storage.CanWriteStatus){nextStatus=0;lastSummary=0;Log(Latest,Environment.TickCount64);}
        }
        catch(IOException e) when (RecordingSpace.Full(e)){Storage.BackOff(Environment.TickCount64);}
        catch(Exception e){Error("关闭记录",e);}
    }
}
