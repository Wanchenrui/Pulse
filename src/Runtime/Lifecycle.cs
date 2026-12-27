using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

static unsafe partial class App
{
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread,uint message,nuint w,nint l);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Native.Message msg,nint hwnd,uint lo,uint hi,uint remove);
    static uint eventThread;
    internal static void Stop()
    {
        if(HudOnly){Shell.Close();return;}
        Ending=true;wake.Set();fastWake.Set();coreWake.Set();HudReady.Set();
        if(eventThread!=0)PostThreadMessageW(eventThread,0x0012,0,0);
    }
    static int RunHud(Guid nonce,int parent,bool open)
    {
        HudOnly=true;
        using var guard=new Mutex(true,@"Local\PulseDesktop4.Hud"+Channel,out bool first);
        if(!first)return 31;
        Link=DesktopLink.CreateHud(nonce,parent);
        try
        {
            Load();
            Bus.WakeCallback=Wake;
            Shell.Init(false);
            Link.Start();
            if(open)Studio.Open();
#if PULSE_UPDATE_TEST
            if(Testing&&Offscreen&&!Soak)UpdateService.StartTest();
#endif
            Shell.Loop();
        }
        finally
        {
            Ending=true;
            Studio.Close();
            settled.Wait(3000);
            Link.Dispose();
            Shell.Dispose();
        }
        return 0;
    }
    static int RunDaemon(bool open,bool viaExplorer)
    {
        OwnSession=true;
        daemonElevated=DesktopLaunch.Elevated;
        eventThread=GetCurrentThreadId();
        PeekMessageW(out _,0,0,0,0);
        Bus.WakeCallback=Wake;
        Load();
        Link=DesktopLink.CreateDaemon(open,viaExplorer);
        var policy=new Thread(Worker){Name="Pulse · scheduler",IsBackground=true};
        var cores=new Thread(CoreLoop){Name="Pulse · core load",IsBackground=true,Priority=ThreadPriority.BelowNormal};
        var fast=new Thread(FastLoop){Name="Pulse · fast sensors",IsBackground=true};
        var io=new Thread(Recorder){Name="Pulse · history",IsBackground=true,Priority=ThreadPriority.BelowNormal};
        bool closed=true;
        try
        {
            Link.Start();
            if(!HudReady.Wait(15000)||Ending)throw new IOException("标准用户界面未能就绪");
            foreground=new ForegroundHook(Bus,OnForeground);
            foreground.Start(!Offscreen);
            io.Start();cores.Start();policy.Start();fast.Start();
            while(!Ending&&Native.GetMessageW(out var msg,0,0,0)>0)
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            Stop();
            if(fast.IsAlive&&!fast.Join(5000))closed=false;
            if(cores.IsAlive&&!cores.Join(2500))closed=false;
            if(policy.IsAlive&&!policy.Join(10000))closed=false;
            if(!records.IsAddingCompleted&&!policy.IsAlive)records.CompleteAdding();
            if(io.IsAlive&&!io.Join(4000))closed=false;
            foreground?.Dispose();
            if(closed)Link.Dispose();
            else Error("退出",new TimeoutException("采集线程未按时完成，请检查恢复日志"));
            eventThread=0;
        }
        return closed?0:36;
    }
    static int Main(string[] args)
    {
        if(args.Length>0&&args[0]=="--apply-update")return UpdateInstaller.Apply(args);
        if(args.Length>0&&args[0]=="--check-update")return UpdateService.CheckConsole(args);
        if(args.Length>0&&args[0]=="--job-keeper")return BrainEngine.RunJobKeeper(args);
        if(args.Contains("--studio"))return Studio.Serve(args);
        Testing=args.Contains("--test");Soak=Testing&&args.Contains("--soak");
        Offscreen=Soak||Testing&&args.Contains("--offscreen");
        if(Testing)Data=Path.Combine(Root,Soak?"soak-data":"test-data");
        try
        {
            Directory.CreateDirectory(Data);
            if(args.Contains("--selftest"))return Checks.Run();
            if(args.Contains("--prepare-plan")&&!Testing)return Migration.Prepare();
            if(args.Contains("--verify-heat"))return VerifyHeatHandoff();
            if(args.Contains("--verify-released"))return VerifyReleased();
            if(args.Length>=3&&args[0]=="--hud"&&Guid.TryParseExact(args[1],"N",out var nonce)&&int.TryParse(args[2],out int parent))
                return RunHud(nonce,parent,args.Contains("--open"));
            if(!Testing&&args.Contains("--dashboard"))return Shell.Dashboard();
            if(args.Contains("--exit"))return Shell.Request(true,false)?0:30;
            if(args.Contains("--preview"))return Shell.Request(false,true)?0:31;
            if(!args.Contains("--import-current")&&Native.FindWindowW("Pulse.Monitor.4"+Channel,"Pulse")!=0)
                return Shell.Request(false,false)?0:30;
            using var mutex=new Mutex(true,@"Local\PulseDesktop4"+Channel,out bool first);
            if(!first)return args.Contains("--import-current")?29:Shell.Request(false,false)?0:30;
            if(args.Contains("--import-current")&&!Testing)return Migration.Import();
            return RunDaemon(args.Contains("--open"),Testing&&args.Contains("--via-explorer"));
        }
        catch(Exception e){Error(HudOnly?"界面启动":"后台启动",e);return 1;}
    }
}
