#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

/// <summary>
/// Single caller from the monitor thread. Temperature identity and kernel times are read
/// synchronously; driver IO, process GPU attribution, endpoint activation, peripherals and network
/// probes never block this path. Each worker has at most one pending wake-up.
/// </summary>
internal sealed class SensorHub : IDisposable
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private readonly object gate=new();
    private readonly CpuCollector cpu=new();
    private readonly IntelPackageWorker package=new();
    private readonly HwInfoCollector hw=new();
    private readonly HwInfoShared sm2=new();
    private readonly ProbeWorker latency=new();
    private readonly WirelessWorker wireless=new();
    private AudioReading sound=new();
    private long audioTime;
    private readonly AutoResetEvent sample=new(false);
    private readonly Thread hardware;
    private readonly uint[] nominal=new uint[64];
    private volatile bool stopping;
    private bool isGaming, sleeping;
    public volatile bool FullGpu=false;
    private bool useNvml, wasWddm, externalReady;
    private GpuActivity activity=GpuActivity.Empty;
    private string activitySource="";
    private VisibleSurface[] visible=[];
    private long desktopTime;
    private int gpuMisses;
    private long startGrace=Environment.TickCount64+1800;
    private long gpuTime, gpuUtc, diskTime, interfaceTime;
    private bool prefetched;
    // Single sampler thread, one signal per full cycle. Never wait for the driver on the frame path.
    internal void Prefetch()
    {
        if (prefetched || stopping || sleeping) return;
        prefetched = true;
        package.Request();
        sample.Set();
    }
    private GpuReading gpu=new();
    private StorageReading disks=new();
    private NetworkReading network=new();

    public static string? ValidateTargets(string direct,string proxy)
    {
        if(!ProbeTarget.Parse(direct,false,out _)) return "目标 A 仅支持 IPv4 或 IPv4:端口，留空可关闭。";
        if(!ProbeTarget.Parse(proxy,true,out _)) return "目标 B 支持 IPv4、IPv4:端口或 http://127.0.0.1:端口/公网IPv4:端口，留空可关闭。";
        return null;
    }

    public SensorHub()
    {
        hardware=new Thread(Run){IsBackground=true,Name="Pulse · hardware",Priority=ThreadPriority.BelowNormal};
        hardware.Start();
    }

    public void Tick(Sample s,bool gaming,bool idle,string direct,string proxy)
    {
        if(stopping) return;
        long now=Environment.TickCount64;
        s.Remote=GetSystemMetrics(0x1000)!=0;
        try {cpu.Read(s,now);} catch { }
        try {hw.Read(s,now);} catch { }
        try {sm2.Read(s,now);} catch { }
        if(!prefetched) package.Request();
        package.Copy(s,Environment.TickCount64);
        lock(gate)
        {
            if(stopping) return;
            isGaming=gaming;
            sleeping=idle;
            bool ready=double.IsFinite(s.GpuTemp) && double.IsFinite(s.Gpu) && double.IsFinite(s.VramUsed) && double.IsFinite(s.GpuPower);
            if(ready) {startGrace=0;gpuMisses=0;} else if(gpuMisses<3) gpuMisses++;
            externalReady=ready;
            useNvml=FullGpu || gpuMisses>=2 && now>=startGrace;
            cpu.Nominal.CopyTo(nominal);
            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if ((!ready||FullGpu) && gpuTime != 0 && now >= gpuTime && now-gpuTime <= 3500 && Sample.ValidStamp(gpuUtc,utc,3500))
            {
                s.GpuDriverStamp = gpuUtc;
                gpu.Publish(s,wasWddm,gpuUtc);
            }
            s.FinishGpuTime(utc);
            if(diskTime!=0 && now-diskTime<=(idle?20000:4500)) disks.Publish(s);
            if(!idle && interfaceTime!=0 && now-interfaceTime<=3500) network.Publish(s);
            if(!idle && audioTime!=0 && now-audioTime<=2500)
            {
                sound.Publish(s);
#if !SENSOR_TEST
                s.AudioPids=sound.Active;
                s.SoundingPids=sound.Sounding;
                s.AudioSessionCount=sound.Active.Length;
                s.SessionsReady=sound.SessionsReady;
                s.AudioAttributionComplete=sound.AttributionComplete;
#endif
            }
            if(!idle && activity.Stamp!=0 && now-activity.Stamp is >=0 and <=3500)
            {
                if(!double.IsFinite(s.NvDec))s.NvDec=activity.DecodePct;
                if(!double.IsFinite(s.NvEnc))s.NvEnc=activity.EncodePct;
#if !SENSOR_TEST
                s.DecodePids=activity.Decode;
                s.EncodePids=activity.Encode;
                s.ComputePids=activity.Compute;
                s.RenderPids=activity.Render;
                s.DecodeProcessCount=activity.Decode.Length;
                s.GpuActivitySource=activitySource;
                s.GpuProcessStamp=activity.Stamp;
#endif
            }
#if !SENSOR_TEST
            if(!idle && desktopTime>0 && now-desktopTime is >=0 and <=3500)
            {
                s.Surfaces=visible;
                if(visible.Length>0 && s.SessionsReady && s.GpuProcessStamp>0)
                    s.ActivityStamp=Math.Min(Math.Min(audioTime,s.GpuProcessStamp),desktopTime);
            }
#endif
            if(!prefetched || idle) sample.Set();
            prefetched=false;
        }
        latency.Tick(s,now,idle,direct,proxy);
        wireless.Tick(s,now,gaming,idle);
    }

    private void Run()
    {
        using var video=new NvmlCollector();
        using var wddm=new WddmCollector();
        using var storage=new StorageCollector();
        using var audio=new AudioCollector();
        using var activityReader=new ActivityCollector();
        var desktop=new DesktopSurfaces();
        var link=new NetworkAndProxyCollector();
        Span<uint> baseMHz=stackalloc uint[64];
        WaitHandle[] signals=[sample,AudioCollector.Changed];
        while(!stopping)
        {
            int signal=WaitHandle.WaitAny(signals);
            if(signal==1)
            {
                // Refresh only the affected subsystem. No COM call on the notification thread.
                lock(gate) if(stopping || sleeping) continue;
                ReadAudio(audio,Environment.TickCount64,false);
                continue;
            }
            bool gaming,idle,nvml,passive;
            lock(gate)
            {
                if(stopping) break;
                gaming=isGaming;idle=sleeping;nvml=useNvml;passive=externalReady&&!FullGpu;
                nominal.CopyTo(baseMHz);
            }
            long now=Environment.TickCount64;
            try
            {
                if(idle)activityReader.Dispose();
                else
                {
                    var readings=activityReader.Read(now);
                    var windows=desktop.Read();
                    lock(gate){activity=readings;activitySource=activityReader.Source;visible=windows;desktopTime=now;}
                }
            }
            catch {activityReader.Dispose();}
            try
            {
                if(idle||passive)
                {
                    video.Dispose();wddm.Dispose();
                    lock(gate)gpuTime=0;
                }
                else if(nvml||now>=startGrace)
                {
                    long queried=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var result=nvml?video.Read(now,gaming):new GpuReading();
                    bool useWindows=!double.IsFinite(result.Temperature);
                    if(useWindows)result=wddm.Read(now);
                    else wddm.Dispose();
                    lock(gate){gpu=result;gpuTime=now;gpuUtc=queried;wasWddm=useWindows;}
                }
            }
            catch {video.Dispose();wddm.Dispose();}
            try
            {
                var result=storage.Read(now,gaming,idle,baseMHz,FullGpu);
                lock(gate) {disks=result;diskTime=now;}
            }
            catch {storage.Dispose();}
            try
            {
                if(idle) link.Suspend();
                else
                {
                    var result=link.Read(now);
                    lock(gate) {network=result;interfaceTime=now;}
                }
            }
            catch {link.Suspend();}
            ReadAudio(audio,Environment.TickCount64,idle);
        }
    }

    private void ReadAudio(AudioCollector audio,long now,bool idle)
    {
        try
        {
            var result=audio.Read(now,idle);
            lock(gate) {sound=result;audioTime=now;}
        }
        catch {audio.Dispose();}
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(stopping) return;
            stopping=true;
            sample.Set();
        }
        package.Dispose();
        latency.Dispose();
        wireless.Dispose();
        if(hardware.Join(1200)) sample.Dispose();
    }
}
