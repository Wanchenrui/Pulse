using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

internal static partial class Checks
{
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern unsafe uint ControlTraceW(ulong handle,string name,uint* properties,uint control);

    private static unsafe bool Losses(string name,out uint events,out uint buffers)
    {
        uint* p=stackalloc uint[1024];
        new Span<uint>(p,1024).Clear();
        p[0]=4096;p[29]=120;
        uint code=ControlTraceW(0,name,p,0); // Read only, isolated session
        events=p[22];buffers=p[25];
        return code==0;
    }

    private static volatile bool busy;
    private static void Load()
    {
        var timer=Stopwatch.StartNew();
        long slice=Stopwatch.Frequency*35/1000;
        while(busy && timer.ElapsedMilliseconds<4800)
        {
            long until=Stopwatch.GetTimestamp()+slice;
            while(Stopwatch.GetTimestamp()<until && busy) Thread.SpinWait(128);
            Thread.Sleep(65);
        }
    }

    private static int Live(int seconds,bool load,bool nvml,bool strictEtw)
    {
        using var proc=Process.GetCurrentProcess();
        using var hub=new SensorHub {FullGpu=nvml};
        PresentListener frames=null;
        Thread thread=null;
        string name="Pulse.SensorCheck."+Environment.ProcessId+"."+proc.SessionId;
        Console.WriteLine($"Live run {seconds}s, graphics={(nvml?"NVML":"automatic")}, one bounded duty-cycle test thread={load}");
        Console.WriteLine("Game/idle inputs are simulated. No games launched, no control operations and no external probe traffic.");
        long t0=Stopwatch.GetTimestamp();
        double[] latencies=new double[seconds];
        int directPower=0;
        int gen=GC.CollectionCount(2), steady=0, visible=0, realFrames=0, signal=0;
        long maxAlloc=0, allocated=0;
        double cpuTime=proc.TotalProcessorTime.TotalMilliseconds, highestBandwidth=0;
        bool resumed=false, wasIdle=false;
        uint lost=0, buffers=0;
        string backend="";
        try
        {
            for(int i=0;i<seconds;i++)
            {
                bool game=i is >=6 and <12, idle=i is >=12 and <15;
                if(idle)
                {
                    frames?.Dispose();
                    frames=null;
                }
                var s=new Sample();
                if(!idle)
                {
                    frames??=new PresentListener();
                    frames.RateFor(Environment.ProcessId,s);
                }
                long before=GC.GetAllocatedBytesForCurrentThread();
                long begin=Stopwatch.GetTimestamp();
                hub.Tick(s,game,idle,"","");
                double latency=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                long alloc=GC.GetAllocatedBytesForCurrentThread()-before;
                if(i>=2)
                {
                    latencies[steady++]=latency;
                    maxAlloc=Math.Max(maxAlloc,alloc);
                    allocated+=alloc;
                }
                if(i==6 && load && s.CpuStamp>0 && s.CpuTemp<72)
                {
                    busy=true;
                    thread=new Thread(Load){IsBackground=true,Priority=ThreadPriority.BelowNormal,Name="Pulse tests – bounded load"};
                    thread.Start();
                }
                if(!game || !(s.CpuTemp<76) || s.Throttled || s.CpuStamp==0) busy=false;
                if(s.CpuPowerSource==CpuPowerPoint.Rapl)
                {
                    if(!(s.CpuPower is >0 and <=1500 && s.CpuPowerWindowMs is >=250 and <=3500 &&
                        s.CpuPowerStamp>0 && s.CpuPowerElapsed>0 && s.CpuEnergyDelta>0))
                        throw new InvalidOperationException("Invalid direct power observation");
                    directPower++;
                }
                double composition=frames?.DesktopRate()??double.NaN;
                if(frames!=null) backend=frames.State;
                if(double.IsFinite(composition)) realFrames++;
                if(s.NetTop.Length>0) visible++;
                if(s.Down>highestBandwidth) highestBandwidth=s.Down;
                if(idle)
                {
                    wasIdle=true;
                    if(double.IsFinite(s.Volume) || double.IsFinite(s.Down) || double.IsFinite(s.Ping) || s.NetTop.Length!=0)
                        throw new InvalidOperationException("Idle should not expose stale audio, LAN or latency values");
                }
                if(i>=18 && double.IsFinite(s.Cpu) && double.IsFinite(s.Down)) resumed=true;
                bool diskReady=s.DiskCount>0 && (!s.Disk1Nvme || s.Disk1Temp>0) && (!s.Disk2Nvme || s.Disk2Temp>0);
                if(s.Cpu>=0 && s.PCore>=0 && s.ECore>=0 && s.GpuTemp>0 && diskReady) signal++;
                if(frames!=null && Losses(name,out uint e,out uint b)) {lost=Math.Max(e,lost);buffers=Math.Max(b,buffers);}
                if(i<22 || i%30==0 || i==seconds-1)
                {
                    proc.Refresh();
                    Console.WriteLine($"{i,4} {(idle?"idle":game?"game":"daily"),5} WS={proc.WorkingSet64/1048576d:F2}MiB private={proc.PrivateMemorySize64/1048576d:F2}MiB " +
                        $"Tick={latency:F3}ms {alloc}B CPU={s.Cpu:F0} P/E={s.PCore:F0}/{s.ECore:F0} {s.CpuTemp:F0}C {s.CpuMHz:F0}MHz " +
                        $"Package={s.CpuPower:F2}W ({s.CpuPowerSource}, {s.CpuPowerWindowMs}ms) GPU={s.GpuTemp:F0}C {s.NvEnc:F0}/{s.NvDec:F0}% disks={s.DiskCount} {s.Disk1Label}={s.Disk1Temp}C/{s.Disk1Ops:F0}IOPS " +
                        (s.DiskCount>1?$"{s.Disk2Label}={s.Disk2Temp}C/{s.Disk2Ops:F0}IOPS ":"")+
                        $"LAN={s.Down/1024:F2}MiB/s Top={s.NetTop.Length>0} volume={s.Volume:F0}% battery={s.Battery:F0}% DWM={composition:F1} " +
                        $"ETW-loss={lost}/{buffers} Gen2={GC.CollectionCount(2)-gen}");
                }
                long wait=(i+1)*1000L-(long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if(wait>0) Thread.Sleep((int)wait);
            }
        }
        finally
        {
            busy=false;
            thread?.Join(500);
            frames?.Dispose();
        }
        proc.Refresh();
        double elapsed=Stopwatch.GetElapsedTime(t0).TotalSeconds;
        double cpu=(proc.TotalProcessorTime.TotalMilliseconds-cpuTime)/elapsed;
        Array.Sort(latencies,0,steady);
        Console.WriteLine($"Main sensor Tick wall time, including driver reads on this path only: avg={latencies.Sum()/steady:F3}ms " +
            $"p50={latencies[steady/2]:F3}ms p95={latencies[(int)Math.Ceiling(steady*.95)-1]:F3}ms max={latencies[steady-1]:F3}ms");
        Console.WriteLine($"Main sensor Tick allocation after startup: sum={allocated}B max={maxAlloc}B. Whole test incl. workers, ETW, I/O and optional load: {cpu:F3} CPU ms/s.");
        Console.WriteLine($"Observed {signal}/{seconds} complete CPU/GPU/dual disk samples, {visible} rankings, {realFrames} DWM readings, " +
                          $"peak down={highestBandwidth/1024:F2}MiB/s, ETW events lost={lost}, real-time buffers lost={buffers}, Gen2 delta={GC.CollectionCount(2)-gen}");
        Console.WriteLine($"Direct RAPL samples: {directPower}/{seconds}");
        if(load && thread==null) Console.WriteLine("Skipped load because the CPU guard did not confirm safe telemetry.");
        Check(wasIdle && resumed,"Local interface and CPU measurements resumed after idle");
        Check(signal>0,"System CPU groups and both desktop NVMe drives returned data");
        if(realFrames>0||strictEtw||backend!="ETW 受限 (5)")
            Check(lost==0 && buffers==0 && realFrames>0,"Sampled DWM while ETW reported no dropped events or buffers, backend "+backend);
        else Console.WriteLine("SKIP DWM: ETW access denied (5). No frame evidence. Use -RequireEtw on an ETW-capable machine to make this mandatory.");
        return 0;
    }
}
