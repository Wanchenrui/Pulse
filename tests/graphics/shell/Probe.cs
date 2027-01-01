using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static Pulse.Native;
namespace Pulse;

// Fixed telemetry and no-op collaborators. No real application data, hotkeys,
// tray icons, global hooks, process changes, updates or focus changes are used.
internal sealed class HardwareEvent { }
internal sealed class PulseSnapshot { }
internal sealed class HudReport { }
// Test-only status for Shell.Status(). Graphics probes never start heap maintenance.
internal static class IdleHeap { internal static string Status => "0,idle"; }
internal static class SensorHub { internal static string ValidateTargets(string direct, string proxy) => null; }
internal static class BrainEngine { internal static string Validate(BrainConfig c) => null; }
internal static class Studio
{
    public static void Open() => throw new Exception("Unexpected Studio launch");
    public static void OpenUpdates() => throw new Exception("Unexpected update navigation");
}
internal static class Checks { public static void Preview() => throw new Exception("Unexpected export"); }
internal static class UpdateService { public static void Check() => throw new Exception("Unexpected update"); }

internal static class App
{
    public static string Channel => ".Probe." + Environment.ProcessId;
    public static string Data => AppContext.BaseDirectory;
    public static string Root => Data;
    public static bool Testing = true, Offscreen = true, Locked, Off, Ending;
    public static Settings Config = new();
    public static Sample Latest = new() { Time=1000, Cpu=18, Gpu=42, CpuTemp=48, CpuMHz=5300, CpuPower=71,
        CpuStamp=1000, CpuSource="HWiNFO · DTS", RuleFlags=5,
        PCore=22,ECore=10, GpuTemp=51, Battery=91,Memory=57, VramUsed=8, VramTotal=12, Severity=2,
        LearningTarget="sample-worker.exe",LearningTargetId="301ffcb3ab5940078d2e4c6d4f14d0ab", BrainStatus="正在观察", Warning="内存紧张", SceneName="桌面" };
    public static readonly SeqLockBus Bus = new();
    public static readonly object Gate = new();
    public static readonly TelemetryBlackboard Board = new();
    public static int Feedback, Exempt;
    public static bool Suppressed;
    public static string Failure;
    public static bool ShouldHideOverlay(nint monitor) => Suppressed;
    public static void Wake() { }
    static List<Action<Settings>> edits;
    public static void Batch(Action input)
    {
        // Match RunEdits draining multiple intents into a single writable copy.
        var batch=edits=new();
        try { input(); }
        finally { edits=null; }
        if (batch.Count>0) Edit(c=>{ foreach(var edit in batch) edit(c); });
    }
    public static void Edit(Action<Settings> edit)
    {
        if (edits!=null) { edits.Add(edit); return; }
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(Config, Json.Default.Settings), Json.Default.Settings);
        edit(copy);
        copy.Revision++;
        Config=copy;
        Shell.Notify();
    }
    public static void Command(string name) => throw new Exception("Unexpected live command " + name);
    public static void ReportStutter() => Feedback++;
    public static void ProtectLastTarget(string id)
    {
        if (id!=Latest.LearningTargetId) throw new Exception("Unexpected target");
        Exempt++;
    }
    public static void Error(string stage, Exception e) => Failure = stage + ": " + e;
}

static unsafe partial class Shell
{
    [DllImport("user32.dll")] static extern nint SendMessageW(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] static extern int GetGuiResources(nint handle,int which);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(Point p, int mode);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint ms);

    static void Check(bool value, string label)
    {
        if (!value || App.Failure != null) throw new Exception(label + " · " + App.Failure + "\n" + Status());
        Console.WriteLine("PASS " + label);
    }

    static nint Pos(int x, int y) => (nint)((uint)(ushort)x | (uint)(ushort)y << 16);
    static void Click(nint h, int x, int y)
    {
        SendMessageW(h, 0x201, 1, Pos(x,y));
        SendMessageW(h, 0x202, 0, Pos(x,y));
    }

    static void Flush()
    {
        long limit=Environment.TickCount64+2000;
        bool more;
        do
        {
            if (App.Failure != null) throw new Exception(App.Failure);
            for (int i = 0; i < 100 && PeekMessageW(out var msg,0,0,0,1); i++) DispatchMessageW(ref msg);
            Step(null);
            more = renderer is Renderer {LastPresentBusy:true} || panelPainter is Renderer {LastPresentBusy:true};
            if (more)
            {
                if (Environment.TickCount64 > limit) throw new TimeoutException(Status());
                var pending=renderer is Renderer {LastPresentBusy:true} r ? r : (Renderer)panelPainter;
                if (pending.PendingWaitable==0) Thread.Sleep(1);
                else if (WaitForSingleObject(pending.PendingWaitable,20)==0)
                {
                    pending.Grant();
                    Step(pending);
                }
            }
        } while(more);
    }

    static void Cycle(bool useLite, bool translucent=false)
    {
        App.Edit(c => { c.Lite=useLite; c.Horizon.Pinned=false; c.Auto=false; c.Page=0; c.Dock="top";
            c.Profiles[0].Opacity=translucent?.72f:-1; });
        App.Latest.Time+=1000;
        Flush();
        string mode=useLite?"Lite":translucent?"DComp":"WIC";
        Check(useLite ? renderer is LiteRenderer : translucent ? renderer is Renderer : renderer is BitmapPainter,
            mode+" respects explicit appearance preferences");
        Check(shown && IsWindowVisible(BarWindow) && !panelOpen && panel==0 && state==HorizonState.Capsule && lite==useLite &&
            rect.W==HudGeometry.Px(196,dpiScale) && rect.H==HudGeometry.Px(26,dpiScale),mode+" physical capsule, lazy drawer");
        long before=Draws, commit=commits;
        for(int i=0;i<80;i++){sampleReady=true;Step(null);}
        Check(Draws==before && commits==commit,mode+" stable warning capsule adds no presentation or commit");

        long clickStart=Stopwatch.GetTimestamp();
        Click(BarWindow,11,11); Flush();
        double click=Stopwatch.GetElapsedTime(clickStart).TotalMilliseconds;
        Check(state==HorizonState.Clarity && !App.Config.Horizon.Pinned,mode+" one click expands without rewriting pin");
        Console.WriteLine($"click-to-submit-ms={click:F2}");
        Click(BarWindow,11,11);Flush();
        Check(!panelOpen,mode+" second click at original reveal point does not open unrelated metric");
        App.Edit(c=>c.Horizon.Pinned=true); Flush();
        overBar=false; overPanel=false; hideAt=Environment.TickCount64; Step(null);
        Check(state==HorizonState.Clarity && InputReady(),mode+" pinned remains interactive after leave");
        ForegroundChanged(new(){Pid=301,ForegroundEpoch=1002,IdentityResolved=0});
        Flush();
        Check(InputReady(),mode+" foreground epoch does not block input on stale slow sample");

        int slotX=frame.Slots[2].X+8;
        var timer=Stopwatch.StartNew();
        Click(BarWindow,slotX,15); Flush();
        Console.WriteLine($"drawer-to-submit-ms={timer.Elapsed.TotalMilliseconds:F2}");
        Check(panelOpen && panelShown && drawer.Tab==HudBlade.Cpu,mode+" slot opens correct drawer");
        int Px(float x)=>HudGeometry.Px(x,panelFrame.DpiScale);
        Click(panel,Px(420),Px(25));Flush();
        Check(drawer.Tab==HudBlade.Brain,mode+" drawer tab click");
        int prior=App.Feedback;
        SendMessageW(panel,0x201,1,Pos(Px(62),Px(322))); SendMessageW(panel,0x202,0,Pos(Px(201),Px(322))); Flush();
        Check(App.Feedback==prior,mode+" cross-button release does not submit");
        Click(panel,Px(62),Px(322)); Flush();
        SendMessageW(Handle,0x312,3,0); Flush();
        Check(App.Feedback==prior+2,mode+" button and hotkey feedback");
        prior=App.Exempt;
        Click(panel,Px(201),Px(322)); Flush();
        Check(App.Exempt==prior+1,mode+" exempt displayed target");

        // Target changed before the new sample reached the on-screen drawer.
        // A stale exemption gesture must never be redirected to another worker.
        string originalId=App.Latest.LearningTargetId;
        App.Latest.LearningTargetId="b8d2b3b2d9d34616b75421ddb47a974c";
        Click(panel,Px(201),Px(322)); Flush();
        Check(App.Exempt==prior+1 && drawer.Notice.Contains("目标已变化"),mode+" stale same-name target protection");
        App.Latest.LearningTargetId="";panelDirty=true;Flush();
        Click(panel,Px(201),Px(322)); Flush();
        Check(App.Exempt==prior+1 && !drawer.CanProtect,mode+" missing identity disables exemption");
        App.Latest.LearningTargetId=originalId;panelDirty=true;Flush();
        Click(panel,Px(347),Px(322));Flush();
        Check(panelOpen && !App.Config.Horizon.Pinned,mode+" live pin edit preserves open drawer");
        Click(panel,Px(347),Px(322));Flush();
        int pinnedRevision=App.Config.Revision;
        SendMessageW(Handle,0x312,2,0);Flush();
        Check(!panelOpen&&state==HorizonState.Capsule&&App.Config.Horizon.Pinned&&App.Config.Revision==pinnedRevision,
            mode+" F9 folds a pinned drawer without changing settings");
        SendMessageW(Handle,0x312,2,0);Flush();
        Check(state==HorizonState.Clarity&&App.Config.Horizon.Pinned&&App.Config.Revision==pinnedRevision,
            mode+" F9 restores the pinned bar without settings I/O");
        Click(BarWindow,slotX,15);Flush();
        Check(panelShown,mode+" pinned drawer reopens after temporary fold");

        App.Suppressed=true;Notify();Flush(); before=Draws;
        for(int i=0;i<50;i++){App.Latest.Cpu=i;sampleReady=true;Step(null);}
        Check(!IsWindowVisible(Handle) && !IsWindowVisible(bitmapWindow) && !IsWindowVisible(panel) &&
            Draws==before && !InputReady(),
            mode+" protected display hides both windows, zero new presents");
        peekActive=true;peekUntil=Environment.TickCount64+3000;dirty=true;Flush();
        Check(peekShown && (GetWindowLongPtrW(peekWindow,-20)&0x280020)==0x80020,mode+" independent click-through peek");
        FinishPeek(); Flush();
        Check(peekWindow==0 && !IsWindowVisible(Handle) && !IsWindowVisible(bitmapWindow),
            mode+" peek release destroys temporary overlay");
        App.Suppressed=false;Notify();Flush();
        Check(shown && state==HorizonState.Clarity,mode+" unprotected display restores pinned bar");
        App.Edit(c=>c.Horizon.Pinned=false);Flush();
        overBar=true; SendMessageW(BarWindow,0x2a1,0,Pos(12,12));Flush();
        Check(state==HorizonState.Clarity,mode+" hover event expands");
        Click(BarWindow,slotX,15);Flush();
        SendMessageW(BarWindow,0x2a3,0,0);
        SendMessageW(panel,0x200,0,Pos(Px(488),Px(26)));Flush();
        Click(panel,Px(488),Px(26));Flush();
        Check(!panelOpen&&hideAt!=Never,mode+" drawer close schedules collapse with the pointer still on the close button");
        hideAt=Environment.TickCount64;Flush();
        Check(state==HorizonState.Capsule,mode+" closing the drawer returns to a compact capsule");
        overBar=true; SendMessageW(BarWindow,0x2a1,0,Pos(12,12));Flush();
        SendMessageW(BarWindow,0x2a3,0,0);hideAt=Environment.TickCount64;Flush();
        Check(state==HorizonState.Capsule,mode+" auto-collapse after leave");
        panelReleaseAt=Environment.TickCount64;Flush();
        Check(panel==0 && panelPainter==null,mode+" idle drawer releases window and surfaces");
        VerifyDrag(mode);
        VerifyScope(mode);
        RepeatTransitions(mode);
        VerifyWake(mode);
        App.Suppressed=true;Flush();releaseAt=Environment.TickCount64;Flush();
        Check(renderer==null && gpuDevice==null,mode+" durable suppression releases rendering device");
        App.Suppressed=false;Flush();
    }

    static void VerifyWake(string mode)
    {
        // Deliver synthetic notifications only to our offscreen HWND. No real
        // power transitions, session switches, media, or user input are used.
        var previous=App.Latest;
        long time=previous.Time;
        void Sample(bool locked=false,bool ready=false)
        {
            App.Latest=new(){Time=time+=1000,Locked=locked,ActivityReady=ready};
            Notify();Flush();
        }
        void Session(nuint code){SendMessageW(Handle,0x2B1,code,0);Flush();}
        void Power(nuint code){SendMessageW(Handle,0x218,code,0);Flush();}
        Session(7);
        Check(!IsWindowVisible(Handle) && !IsWindowVisible(bitmapWindow),mode+" lock hides HUD");
        Power(4);Sample(locked:true);Power(18);
        Check(App.Locked&&!shown&&wakeUntil==Never,mode+" display resume cannot override session lock");
        long draws=Draws;
        Session(8);Sample();
        for(int i=0;i<12;i++)Flush();
        Check(!shown&&Draws==draws&&!InputReady()&&wakeUntil!=Never&&NextDeadline()<=wakeUntil,
            mode+" unlock waits for activity, redraws cannot advance warmup");
        App.Suppressed=true;Sample(ready:true);
        Check(!shown&&Draws==draws&&wakeUntil==Never,mode+" recovered video protection has no intermediate reveal");
        App.Suppressed=false;Sample(ready:true);
        Check(shown&&InputReady(),mode+" fresh desktop sample restores interaction");
        Power(4);Power(18);
        Check(!shown,mode+" suspend cannot reuse a pre-sleep ready sample");
        Sample();Sample();bool second=shown;Sample();
        Check(!second&&shown&&wakeUntil==Never,mode+" missing activity provider resumes after three fresh samples");
        Power(4);Power(18);Sample();
        wakeUntil=Environment.TickCount64;Flush();
        Check(shown&&wakeUntil==Never,mode+" slow provider fallback uses a one-shot deadline");
        previous.Time=time+1000;App.Latest=previous;Notify();Flush();
    }

    static void VerifyDrag(string mode)
    {
        int before=App.Config.Revision;
        SendMessageW(BarWindow,0x201,1,Pos(12,12));
        SendMessageW(BarWindow,0x200,1,Pos(14,14));
        bool captured=pressPending&&!dragging;
        SendMessageW(BarWindow,0x200,1,Pos(33,33));
        bool started=dragging&&!pressPending;
        SendMessageW(BarWindow,0x1F,0,0);Flush();
        Check(captured && started && !dragging && App.Config.Revision==before && rect.L==-30000,
            mode+" drag threshold and cancellation with no settings mutation");

        SendMessageW(BarWindow,0x201,1,Pos(12,12));
        DragOutside(false,new Point{X=rect.R+3,Y=rect.T+5});
        bool rescued=dragging;
        SendMessageW(BarWindow,0x1F,0,0);Flush();
        Check(rescued && !dragging && !dragSink && !pressPending,mode+" fast drag crossing window bounds");

        SendMessageW(BarWindow,0x201,1,Pos(12,12));
        SendMessageW(BarWindow,0x200,1,Pos(55,55));
        // The fixture emulates the final drag point, without moving a window
        // or the physical cursor onto a user's display.
        var work=screens[0].Work;
        rect=new Rect(work.L+(work.W-rect.W)/2,work.T,rect.W,rect.H);
        EndDrag(true);Flush();
        Check(!expanded && App.Config.Dock=="top" && Math.Abs(App.Config.DockOffset-5000)<20 &&
              App.Config.Revision==before+1 && rect.L==-30000,mode+" drop re-docks without a stray click");
    }

    static void VerifyScope(string mode)
    {
        nint here=monitorHandles[0];
        nint other=monitorHandles.Count>1 ? monitorHandles[1] : (nint)(-2);
        provisionalMonitor=other; provisionalUntil=Environment.TickCount64+1800;
        Flush();
        Check(shown && InputReady() && ProtectMonitor(other) && !ProtectMonitor(here),
            mode+" fullscreen on another monitor leaves the local bar interactive");
        provisionalMonitor=here;Flush();
        Check(!shown && !ProtectMonitor(other),mode+" local fullscreen alone suppresses this bar");
        provisionalUntil=Environment.TickCount64; Flush();
        Check(shown && !protectedScreen,mode+" provisional fullscreen protection expires");
    }

    static void RepeatTransitions(string mode)
    {
        using var self=Process.GetCurrentProcess();
        nint handle=self.Handle;
        const int count=32;
        var barTimes=new double[count];
        var drawerTimes=new double[count];
        int gdi=0, user=0;
        for(int i=-1;i<count;i++)
        {
            long start=Stopwatch.GetTimestamp();
            Click(BarWindow,12,12);Flush();
            if(i>=0)barTimes[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if(state!=HorizonState.Clarity)throw new Exception("Expected expanded bar");
            start=Stopwatch.GetTimestamp();
            Click(BarWindow,frame.Slots[2].X+10,18);Flush();
            if(i>=0)drawerTimes[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if(!panelShown||drawer.Tab!=HudBlade.Cpu)throw new Exception("Expected active drawer");

            SendMessageW(BarWindow,0x2a3,0,0);hideAt=Environment.TickCount64;Flush();
            if(panelOpen||state!=HorizonState.Capsule)throw new Exception("Expected capsule");
            if(i<0){gdi=GetGuiResources(handle,0); user=GetGuiResources(handle,1);}
            Thread.Sleep(10);
        }
        int deltaGdi=GetGuiResources(handle,0)-gdi,deltaUser=GetGuiResources(handle,1)-user;
        Array.Sort(barTimes);Array.Sort(drawerTimes);
        Console.WriteLine($"{mode} transitions={count} GDI={gdi} USER={user} GDI-delta={deltaGdi} USER-delta={deltaUser}");
        Console.WriteLine($"{mode} re-expand-ms median={barTimes[16]:F2} p95={barTimes[30]:F2} max={barTimes[^1]:F2}");
        Console.WriteLine($"{mode} re-open-ms median={drawerTimes[16]:F2} p95={drawerTimes[30]:F2} max={drawerTimes[^1]:F2}");
        Check((!lite || gdi>0) && user>0 && deltaGdi<=2 && deltaUser<=2,mode+" resource stability over repeated transitions");
    }

    static void VerifyDriveLabels()
    {
        var b=new BarSlot();
        var slot=new Slot("drives","stack");
        var s=new Sample{Time=1000,DiskCount=1,Disk1Label="D/F",Disk1Temp=39,Disk1Ops=0};
        Catalog.Fill(b,slot,s,App.Board);
        Check(b.Label=="D/F 盘" && b.Value=="39" && b.Severity==0 && !Catalog.Info("drives",s).Contains("盘 2"),
            "single physical disk has no second temperature or phantom warning");
        s.DiskCount=2;s.Disk2Label="Q";s.Disk2Temp=69;
        Catalog.Fill(b,slot,s,App.Board);
        Check(b.Label=="D/F · Q" && b.Value=="39 / 69" && b.Severity==2 &&
            Catalog.Info("drives",s).Contains("Q 盘"), "two physical disks show correct letters and hot reading");
        s.Disk1Temp=double.NaN;
        Catalog.Fill(b,slot,s,App.Board);
        Check(b.Value=="— / 69" && b.Severity==2,"missing primary temperature does not hide second disk");
        Catalog.Fill(b,new Slot("disk2Read"),s,App.Board);
        Check(b.Label=="Q 读" && Catalog.All[Catalog.Map["disk2Read"]].Name=="盘 2 读", "stable replay IDs and live disk label");
    }

    static void MeasureMaterials()
    {
        var theme=new ThemeManifest(0);
        foreach(var dim in new[]{ (1150,60), (650,450) })
        {
            var pixels=(uint*)NativeMemory.Alloc((nuint)(dim.Item1*dim.Item2), sizeof(uint));
            try
            {
                var samples=new double[12];
                for(int i=0;i<samples.Length;i++)
                {
                    long start=Stopwatch.GetTimestamp();
                    SurfaceMaterial.Bake(pixels,dim.Item1,dim.Item2,1.25f,theme,.96f,15,1);
                    samples[i]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                Array.Sort(samples);
                Console.WriteLine($"material-{dim.Item1}x{dim.Item2}-ms median={samples[6]:F3} max={samples[^1]:F3}");
            }
            finally { NativeMemory.Free(pixels); }
        }
    }

    static int Main(string[] args)
    {
        if (MonitorFromPoint(new Point{X=-30000,Y=-30000},0)!=0 ||
            MonitorFromPoint(new Point{X=-30000,Y=-29200},0)!=0)
            throw new InvalidOperationException("Test point is on a real monitor");
        try
        {
            VerifyDriveLabels();
            App.Board.Push(App.Latest);
            if(args.Contains("visual")) return CompareStill();
            Init(false);
            if (args.Contains("idle")) return IdleBench();
            if (args.Contains("residency")) return Residency();
            Cycle(false,true); Cycle(false); Cycle(true);
            VerifyInputEdges();
            VerifyReadout();
            MeasureMaterials();
            nint foreground=GetForegroundWindow();
            Check(foreground==0 || foreground!=BarWindow && foreground!=Handle && foreground!=panel, "no activation");
            var timer=new Thread(() =>
            {
                Thread.Sleep(100);
                for(int i=0;i<500;i++)Notify();
                Thread.Sleep(120);
                Close();
            }) { IsBackground=true };
            timer.Start();Loop();timer.Join();
            Check(App.Ending,"message pump coalesces burst and exits");
            Console.WriteLine(Status());
            return 0;
        }
        catch(Exception e){Console.WriteLine("FAIL "+e);return 1;}
        finally{Dispose();}
    }
}
