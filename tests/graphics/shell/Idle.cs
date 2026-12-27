using System.Diagnostics;
using System.Runtime.InteropServices;
using static Pulse.Native;

namespace Pulse;

static unsafe partial class Shell
{
    [DllImport("kernel32.dll", EntryPoint="GetModuleHandleW", CharSet=CharSet.Unicode)]
    static extern nint Loaded(string name);

    static int IdleBench()
    {
        if (!App.Offscreen || !App.Testing) throw new InvalidOperationException();
        var watch = Stopwatch.StartNew();
        using var proc = Process.GetCurrentProcess();
        void Log(string stage)
        {
            proc.Refresh();
            double ws = proc.WorkingSet64 / 1048576d, priv = proc.PrivateMemorySize64 / 1048576d;
            Console.WriteLine($"{watch.Elapsed.TotalSeconds:F3} {stage} WS={ws:F2} private={priv:F2} threads={proc.Threads.Count} "+
                $"CPUms={proc.TotalProcessorTime.TotalMilliseconds:F1} handles={proc.HandleCount} "+
                $"GDI={GetGuiResources(proc.Handle,0)} USER={GetGuiResources(proc.Handle,1)} draws={Draws} "+
                $"commits={commits} device={gpuDevice?.Generation??0} module-loaded={Loaded("d3d11.dll")!=0} "+
                $"shown={shown} panel={panelShown} bitmap-paints={bitmapBar?.Paints??0} "+
                $"ex=0x{GetWindowLongPtrW(BarWindow,-20):X} size={rect.W}x{rect.H}");
        }
        void Advance(int ms)
        {
            long end = watch.ElapsedMilliseconds + ms, tick = watch.ElapsedMilliseconds + 1000;
            while (watch.ElapsedMilliseconds < end)
            {
                long delay = Math.Min(100, end - watch.ElapsedMilliseconds);
                long due = NextDeadline();
                if (due!=Never) delay=Math.Min(delay,due-Environment.TickCount64);
                Thread.Sleep((int)Math.Max(1,delay));
                if (tick<=watch.ElapsedMilliseconds)
                {
                    tick+=1000;
                    var s=App.Latest;
                    App.Latest = new Sample {Time=s.Time+1000,Cpu=(s.Cpu+3)%100,Gpu=s.Gpu,CpuTemp=s.CpuTemp,
                        CpuPower=s.CpuPower,CpuMHz=s.CpuMHz,PCore=s.PCore,ECore=s.ECore,GpuTemp=s.GpuTemp,
                        Memory=s.Memory,Battery=s.Battery,VramUsed=s.VramUsed,VramTotal=s.VramTotal,
                        Severity=2,Warning=s.Warning,SceneName=s.SceneName,BrainStatus=s.BrainStatus};
                    App.Board.Push(App.Latest);
                    Notify();
                }
                Flush();
            }
        }
        double ExpandOnce()
        {
            long t=Stopwatch.GetTimestamp();
            Click(BarWindow,11,11); Flush();
            if (!shown || !InputReady() || state!=HorizonState.Clarity) throw new Exception("No interactive expanded bar");
            return Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        double DrawerOnce()
        {
            long t=Stopwatch.GetTimestamp();
            Click(BarWindow,frame.Slots[2].X+10,15); Flush();
            if (!panelShown || drawer.Tab!=HudBlade.Cpu)throw new Exception("No CPU panel");
            return Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        void Fold()
        {
            SendMessageW(BarWindow,0x2A3,0,0); hideAt=Environment.TickCount64; Flush();
            if (panelShown||state!=HorizonState.Capsule||!InputReady()) throw new Exception("Fold failed");
        }
        App.Edit(c=>{ c.Auto=false;c.Page=0;c.Lite=false;c.Horizon.Pinned=false; });
        Log("created");
        Flush();Log("pill");
        Check(shown && IsWindowVisible(BarWindow) && !IsWindowVisible(Handle) && !lite && CpuBar &&
            ((long)GetWindowLongPtrW(BarWindow,-20)&0x280000)==0 && InputReady() && !panelShown && !App.Config.Lite,
            "idle native hit test, no layered bar");
        Advance(6500); Log("idle");
        Check(deviceGen==0 && pendingDevice==null && gpuDevice==null && commits==0 && Draws>1,
            "changing telemetry produces bitmap updates without creating a D3D device");
        long painted=bitmapBar.Paints, submitted=Draws;
        bitmapBar.RefreshClient(true);
        Check(bitmapBar.Paints>painted && Draws==submitted,"WM_PAINT restores retained pixels without a new draw");
        Check(App.Config.Horizon.Pinned==false && SendMessageW(BarWindow,0x84,0,0)==1,"unmodified config and native hit test");
        double first=ExpandOnce();
        Console.WriteLine($"click-ms={first:F3}");
        double initialPanel=DrawerOnce();
        Console.WriteLine($"drawer-ms={initialPanel:F3}");
        Log("first-drawer");
        Check(gpuDevice==null && pendingDevice==null && CpuBar && panelPainter is BitmapPainter,
            "both clicks completed before any GPU startup");
        // Reopen a fresh drawer while the worker is loading the driver.
        // Issuing another factory creation here can serialize both threads.
        DestroyPanel();
        pendingDevice=new DeviceRequest();
        Thread.Sleep(20);
        Console.WriteLine($"drawer-during-startup-ms={DrawerOnce():F3}");
        Check(CpuBar && panelPainter is BitmapPainter && pendingDevice==null && gpuDevice==null && InputReady(),
            "a click during acceleration keeps a responsive software drawer");
        HidePop();hideAt=Never;Flush();
        long promoted=watch.ElapsedMilliseconds;
        double maxStep=0;
        while ((gpuDevice==null||!shown||handoff!=0) && watch.ElapsedMilliseconds-promoted<5000)
        {
            Thread.Sleep(4);
            var start=Stopwatch.GetTimestamp();
            Flush();
            maxStep=Math.Max(maxStep,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if(!shown&&handoff==0)throw new Exception("No visible surface during promotion");
        }
        Console.WriteLine($"promotion-ms={watch.ElapsedMilliseconds-promoted} max-step-ms={maxStep:F3}");
        Check(gpuDevice!=null && !lite && InputReady(),"full DComp available on demand");
        Advance(75);
        Check(!IsWindowVisible(bitmapWindow) && IsWindowVisible(Handle) && coverUntil==Never,"only one interactive surface after promotion");
        DrawerOnce();Advance(200);Log("warm-drawer");
        Fold();
        RepeatTransitions("DComp");
        Log("folded");
        Advance(17000);Log("folded-17s");
        Check(gpuDevice==null && cachedGpu==null && pendingDevice==null && CpuBar && !lite && shown &&
            !IsWindowVisible(Handle) && IsWindowVisible(bitmapWindow) && InputReady() && !App.Config.Lite,
            "inactive client releases D3D without changing mode");
        VerifyDrag("idle");VerifyScope("idle");VerifyWake("idle");
        App.Suppressed=true;Notify();Flush();releaseAt=Environment.TickCount64;Flush();
        long silent=Draws;Advance(1200);Log("protected");
        Check(!shown && !panelShown && Draws==silent && gpuDevice==null && !IsWindowVisible(bitmapWindow) &&
            !IsWindowVisible(Handle),"long hide, no ordinary work");
        long wake=Stopwatch.GetTimestamp();
        App.Suppressed=false;Notify();Flush();
        Console.WriteLine($"wake-ms={Stopwatch.GetElapsedTime(wake).TotalMilliseconds:F3}");
        Advance(1200);Log("restored-1s");
        Check(shown && CpuBar && gpuDevice==null && pendingDevice==null && InputReady() &&
            GetForegroundWindow()!=BarWindow && GetForegroundWindow()!=Handle,"non-activating interactive restore");
        Console.WriteLine($"re-expand-after-release-ms={ExpandOnce():F3}");
        Fold();
        RepeatTransitions("cold-short");
        Advance(800);Log("short");
        Check(CpuBar && pendingDevice==null && gpuDevice==null,"short interactions avoid startup thrash");
        panelReleaseAt=Environment.TickCount64;Flush();
        int gdi=GetGuiResources(proc.Handle,0), user=GetGuiResources(proc.Handle,1);
        double releasePeak=0;
        for(int i=0;i<7;i++)
        {
            ExpandOnce();
            hideAt=Never;
            promoteAt=Environment.TickCount64;Flush();
            if(i==0)
            {
                Fold();
                Check(pendingDevice==null && gpuDevice==null && InputReady(),"collapse cancels an unfinished promotion");
                continue;
            }
            if(i==1)
            {
                SendMessageW(BarWindow,0x201,1,Pos(12,12));
                Advance(350);
                Check(pressPending && CpuBar && GetCapture()==bitmapWindow,"press keeps the active hit surface until release");
                SendMessageW(BarWindow,0x1F,0,0);
            }
            long until=Environment.TickCount64+5000;
            while(CpuBar && Environment.TickCount64<until)
            {
                Thread.Sleep(4);Flush();
                if(!IsWindowVisible(Handle) && !IsWindowVisible(bitmapWindow)) throw new Exception("Blank handoff");
            }
            if(CpuBar || !IsWindowVisible(Handle) || gpuDevice==null || !InputReady())
            {
                Log("failed");
                throw new Exception($"Lost accelerated surface on cycle {i} press={pressPending} drag={dragging} "+
                    $"promote={promoteAt} pending={pendingDevice!=null} expanded={expanded} hide={hideAt} now={Environment.TickCount64}\n"+Status());
            }
            if(i==2)
            {
                App.Suppressed=true;Notify();Flush();
                Check(!IsWindowVisible(Handle) && !IsWindowVisible(bitmapWindow) && coverUntil==Never && !InputReady(),
                    "protection dismisses both surfaces during handoff");
                App.Suppressed=false;Notify();Flush();
            }
            if(i==3)
            {
                Click(bitmapWindow,frame.Slots[2].X+10,15);Flush();
                Check(!panelOpen && !pressPending,"delayed clicks from the old client are discarded");
                overBar=true; overAt=lastExpansion=0; wheel=0;
                SendMessageW(bitmapWindow,0x20A,60u<<16,0);
                int stale=wheel;
                SendMessageW(Handle,0x20A,60u<<16,0);
                Check(stale==0 && wheel==60,"only the new client accepts wheel input after promotion");
                overBar=false;wheel=0;
            }
            Fold();
            discardAt=Environment.TickCount64;
            long dropping=Stopwatch.GetTimestamp();
            Flush();
            releasePeak=Math.Max(releasePeak,Stopwatch.GetElapsedTime(dropping).TotalMilliseconds);
            if(!CpuBar || !IsWindowVisible(bitmapWindow) || IsWindowVisible(Handle) || gpuDevice!=null ||
                pendingDevice!=null || cachedGpu!=null || !InputReady() || discardAt!=Never)
                throw new Exception("Unreleased promotion");
        }
        Advance(1750);Log("final");
        int dg=GetGuiResources(proc.Handle,0)-gdi, du=GetGuiResources(proc.Handle,1)-user;
        Console.WriteLine($"GPU roundtrips=6 GDI-delta={dg} USER-delta={du} max-release-ms={releasePeak:F2}");
        Check(dg<=2 && du<=2 && !lite && !App.Config.Lite,"six promotion and idle cycles preserve native resources");
        return 0;
    }
}
