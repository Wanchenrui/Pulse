using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace Pulse;

// No windows, hooks, ETW sessions, games, writes to system settings, or scheduling changes.
// The optional read-only probe publishes the foreground to its own private bus.
internal static partial class Regression
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out int pid);

    static int Probe(string source, int n)
    {
        var bus=new SeqLockBus();
        int notifications=0;
        using var hook=new ForegroundHook(bus,_=>Interlocked.Increment(ref notifications));
        var hw=new HwInfoCollector();
        bool cold=hook.Reconcile(true);
        if(!cold || !bus.Plane3Foreground.TryRead(out var initial) || initial.ForegroundEpoch!=1) return 11;
        // Reproduce a lost event privately. An unchanged OS foreground must supersede a stale PID.
        var stale=new ForegroundPlane{Pid=int.MaxValue,Hwnd=-1,ForegroundEpoch=bus.NextForegroundEpoch()};
        bus.Plane3Foreground.Publish(in stale);
        hook.Start(false);
        if(!bus.Plane3Foreground.TryRead(out var repaired)||repaired.Pid==stale.Pid||repaired.ForegroundEpoch!=3)return 12;
        var watch=Stopwatch.StartNew();
        Console.WriteLine("elapsedMs,stable,matched,identity,previousMatched,previousAlive,previousAgeMs,game,epoch,repairs,pollUs,hwAgeMs");
        int failed=0;
        for(int i=0;i<n;i++)
        {
            long remaining=i*250-watch.ElapsedMilliseconds;
            if(remaining>0)Thread.Sleep((int)remaining);
            var first=GetForegroundWindow();
            GetWindowThreadProcessId(first,out int pid);
            long mark=Stopwatch.GetTimestamp();
            bool valid=hook.Reconcile(true);
            var us=Stopwatch.GetElapsedTime(mark).TotalMicroseconds;
            bus.Plane3Foreground.TryRead(out var actual);
            bool stable=first!=0&&pid>0&&first==GetForegroundWindow();
            bool ok=valid&&actual.Pid==pid&&actual.Hwnd==first;
            if(stable&&!ok)failed++;
            int previous=-1,priorAlive=-1,game=0;
            long age=-1,hwAge=-1;
            if(i%4==0)
            {
                try
                {
                    using var input=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var doc=JsonDocument.Parse(input);
                    var root=doc.RootElement;
                    int oldPid=root.GetProperty("foregroundPid").GetInt32();
                    age=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-root.GetProperty("time").GetInt64();
                    previous=oldPid==pid?1:0;
                    priorAlive=JobSafety.ReadCreationTime(oldPid,out _)?1:0;
                }
                catch(IOException){}
                catch(JsonException){}
                var snap=new Sample();
                hw.Read(snap,Environment.TickCount64);
                snap.FinishGpuTime(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                hwAge=snap.GpuPowerAgeMs;
            }
            if(stable)
            {
                try
                {
                    using var process=Process.GetProcessById(pid);
                    if(SceneClassifier.Game(process.ProcessName+".exe"))game=1;
                }
                catch(ArgumentException){}
                catch(InvalidOperationException){}
            }
            Console.WriteLine($"{watch.ElapsedMilliseconds},{(stable?1:0)},{(ok?1:0)},{actual.IdentityResolved},{previous},{priorAlive},{age},{game},{actual.ForegroundEpoch},{hook.Repairs},{us:0.0},{hwAge}");
        }
        return failed==0 ? 0 : 13;
    }

    static int Main(string[] args)
    {
        if(args.Length==3 && args[0]=="--foreground" && int.TryParse(args[2],out var count) && count is >=1 and <=2400)
            return Probe(args[1],count);
        if(args.Length==2 && args[0]=="--integration") return Integration(args[1]);
        if(args.Length!=0)return 2;
        foreach(var line in Run())Console.WriteLine(line);
        return output.Any(x=>x.Contains("需复核"))?1:0;
    }
}
