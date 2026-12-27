using System.Diagnostics;
using System.Runtime.InteropServices;
namespace Pulse;

// Minimal fixture dependencies. In particular there is no network provider.
internal static class App
{
    public static readonly bool OwnSession = false;
    public static readonly string Channel = $".{Environment.ProcessId}.{Guid.NewGuid():N}.Test";
}
internal static class NetworkTop
{
    public static void Attach(ulong session) {}
    public static void Detach(ulong session) {}
    public static bool Observe(Guid provider,ushort id,nint payload,ushort count) => false;
}
internal sealed class Sample
{
    public int FrameCount,Spikes;
    public double Low=double.NaN,P99=double.NaN;
    public int[] Bins = new int[7];
}

// Read-only diagnostic access to the production collector, plus a flush of this
// test's private session. No event rewriting and no synthetic queue insertion.
internal sealed partial class PresentListener
{
    internal string TraceName => sessionName;
    internal uint FlushProbe()
    {
        if (session==0 || !sessionName.StartsWith("PulseLab.Present.")) throw new InvalidOperationException("No test session");
        return ControlTraceW(session,null,props,3);
    }
    internal uint QueryProbe()
    {
        int bytes=4224;
        nint p=Zero(bytes);
        try
        {
            var options=new Properties{bytes=(uint)bytes,nameOffset=120};
            Marshal.StructureToPtr(options,p,false);
            return ControlTraceW(0,sessionName,p,0);
        }
        finally { Marshal.FreeHGlobal(p); }
    }
    internal long[] Stamps()
    {
        lock(dataLock)
        {
            Queue<long> longest=null;
            foreach(var row in history.Values) if(longest==null||row.Count>longest.Count)longest=row;
            return longest?.ToArray()??[];
        }
    }
}
internal sealed unsafe partial class Renderer
{
    internal int Submit(uint flags,out long enter,out long leave)
    {
        if(flags==0) Copy(backBuffer,canvas);
        var present=(delegate* unmanaged[Stdcall]<nint,uint,uint,int>)V(chain,8);
        enter=Stopwatch.GetTimestamp();
        int hr=present(chain,0,flags);
        leave=Stopwatch.GetTimestamp();
        return hr;
    }
}

internal static unsafe class Probe
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern nint CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,nint parent,nint menu,nint module,nint param);
    [DllImport("user32.dll")] static extern int DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll")] static extern nint CreateWaitableTimerExW(nint security,nint name,uint flags,uint access);
    [DllImport("kernel32.dll")] static extern int SetWaitableTimer(nint timer,long* due,int period,nint proc,nint arg,int resume);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint target,uint timeout);
    [DllImport("kernel32.dll")] static extern int CloseHandle(nint handle);
    static readonly long F=Stopwatch.Frequency;
    static readonly int Self=Environment.ProcessId;
    static bool passed=true;
    static void Check(bool value,string name)
    {
        passed &= value; Console.WriteLine((value?"PASS ":"FAIL ")+name);
    }
    static void Wait(nint timer,long target)
    {
        long left=target-Stopwatch.GetTimestamp();
        if(left<=0)return;
        long due=-Math.Max(1,left*10000000/F);
        if(SetWaitableTimer(timer,&due,0,0,0,0)==0 || WaitForSingleObject(timer,1000)!=0)
            throw new InvalidOperationException("local waitable timer failed");
    }
    readonly record struct Reference(double Fps,double Low,double P99,int Spikes);
    static Reference Calculate(long[] ends)
    {
        // Compute independently from the ordered caller timestamps, then again
        // from the recorded successful ETW events. Keep the two timebases separate.
        int n=ends.Length-1;
        if(n<1)return new(double.NaN,double.NaN,double.NaN,0);
        var oldest=Array.FindIndex(ends,t=>ends[^1]-t<=1.15*F);
        double fps=(n-oldest)*F/(double)(ends[^1]-ends[oldest]);
        var times=ends.Skip(1).Zip(ends,(t,prev)=>(t-prev)*1000d/F).OrderByDescending(x=>x).ToArray();
        double p99=times[n-(int)Math.Ceiling(.99*n)];
        double low=1000/times.Take((int)Math.Ceiling(.01*n)).Average();
        double threshold=Math.Max(16.67,2.5*times[n-1-n/2]);
        return new(fps,low,p99,times.Count(x=>x>threshold));
    }

    static Sample Exercise(Renderer renderer,PresentListener listener,nint timer,nint hwnd,int hz,bool gaps)
    {
        string label=gaps?"gaps":"smooth";
        int n=(int)(hz*1.45);
        long period=(long)Math.Round(F/(double)hz);
        var planned=new bool[n];
        if(gaps)for(int j=1;j<=6;j++) planned[j*n/7]=true;
        var after=new long[n];var before=new long[n];var hr=new int[n];
        renderer.Submit(0,out _,out _);
        listener.RateFor(0,new());
        listener.RateFor(Self,new());
        bool enabled=SpinWait.SpinUntil(() => listener.State.StartsWith("DXGI",StringComparison.Ordinal)
            || listener.State.StartsWith("D3D9",StringComparison.Ordinal),3000);
        Check(enabled,"deferred ETW provider subscription became ready before first test frame");
        Console.WriteLine($"case={label} source={listener.State} targetPid={Self} requestedHz={hz} frames={n} extraGapMs=45");
        bool seen=false;
        int tests=0,testOk=0;
        long next=Stopwatch.GetTimestamp()+F/20;
        for(int i=0;i<n;i++)
        {
            if(planned[i])next+=45*F/1000;
            Wait(timer,next);
            if(i%31==0)
            {
                int tr=renderer.Submit(1,out _,out _); // DXGI_PRESENT_TEST, no frame
                tests++;if(tr==0)testOk++;
            }
            hr[i]=renderer.Submit(0,out before[i],out after[i]);
            seen |= GetForegroundWindow()==hwnd;
            next+=period;
            if(next<after[i]+period/3) next=after[i]+period;
        }
        uint flush=listener.FlushProbe();
        var start=Stopwatch.GetTimestamp();
        long[] q;
        do
        {
            q=listener.Stamps();
            if(q.Length>=n)break;
            Thread.Sleep(10);
        }while(Stopwatch.GetTimestamp()-start<F*1.3);
        var result=new Sample();
        double rate=listener.RateFor(Self,result);
        int matching=0;
        double maxMs=0;
        using(var csv=new StreamWriter($"frames-{hz}-{label}.csv",false))
        {
            csv.WriteLine("Index,ExtraGapMs,TestOnlyBefore,HResult,EnterQpc,ReturnQpc,SuccessfulEtwQpc,CallerIntervalMs,EtwIntervalMs");
            for(int i=0;i<n;i++)
            {
                long t=i<q.Length?q[i]:0;
                if(t>=before[i]&&t<=after[i])matching++;
                if(t!=0)maxMs=Math.Max(maxMs,(after[i]-t)*1000d/F);
                double a=i==0?0:(after[i]-after[i-1])*1000d/F;
                double b=i==0||t==0?0:(q[i]-q[i-1])*1000d/F;
                csv.WriteLine($"{i},{(planned[i]?45:0)},{(i%31==0?1:0)},{hr[i]},{before[i]},{after[i]},{t},{a:F5},{b:F5}");
            }
        }
        Reference cpu=Calculate(after),etw=Calculate(q);
        Console.WriteLine($"qpc={F} successful={hr.Count(h=>h==0)} testOnly={tests} testSOk={testOk} ETW={q.Length} matched={matching} flush={flush} returnMinusEtwMaxMs={maxMs:F5}");
        Console.WriteLine($"caller fps={cpu.Fps:F3} low={cpu.Low:F3} p99ms={cpu.P99:F4} spikes={cpu.Spikes}");
        Console.WriteLine($"ETW    fps={rate:F3} low={result.Low:F3} p99ms={result.P99:F4} spikes={result.Spikes} intervals={result.FrameCount} bins={string.Join(',',result.Bins)}");
        Check(!seen,"test HWND never foreground");
        Check(hr.All(h=>h==0) && q.Length==n && matching==n,"all frames paired in API call bounds, no TEST presents counted");
        Check(result.FrameCount==n-1 && result.Bins.Sum()==result.FrameCount,"one interval per pair and histogram conservation");
        Check(Math.Abs(etw.Fps-rate)<1e-6 && Math.Abs(etw.P99-result.P99)<1e-6 &&
              Math.Abs(etw.Low-result.Low)<1e-6 && etw.Spikes==result.Spikes,"ETW metrics match independent calculation");
        Check(Math.Abs(result.P99-cpu.P99)<1.2 && Math.Abs(result.Low-cpu.Low)<Math.Max(2,.08*cpu.Low) &&
              Math.Abs(result.Spikes-cpu.Spikes)<=1,"caller timing confirms 1% low, P99 and spike count");
        return result;
    }

    static int Main(string[] args)
    {
        nint hwnd=0,timer=0;
        var listener=new PresentListener();
        Console.WriteLine($"session={listener.TraceName}");
        if(!listener.TraceName.StartsWith("PulseLab.Present.",StringComparison.Ordinal)
           || !listener.TraceName.EndsWith(App.Channel,StringComparison.Ordinal) || App.OwnSession)
            throw new InvalidOperationException("Refusing to operate outside a private test session");
        try
        {
            int hz=int.Parse(args[0]);
            // No ShowWindow, no foreground API, no screen reads and no simulated input.
            hwnd=CreateWindowExW(0x08200080,"STATIC","Pulse verification",0x80000000,-30000,-30000,320,56,0,0,0,0);
            timer=CreateWaitableTimerExW(0,0,2,0x00100002);
            if(hwnd==0||timer==0)throw new InvalidOperationException("hidden HWND or timer unavailable");
            using var renderer=new Renderer(hwnd);
            renderer.Draw(new(){Width=320,Height=56,Slots=[new(){Width=320,Label="Pulse",Value="ETW",Style="label"}]});
            Sample normal=Exercise(renderer,listener,timer,hwnd,hz,false);
            Sample slow=Exercise(renderer,listener,timer,hwnd,hz,true);
            Check(slow.Spikes>=6 && slow.P99>=42 && slow.Low<normal.Low && slow.P99>normal.P99,
                  "six long gaps lower the slowest percentile and raise P99");
            Check(double.IsNaN(listener.RateFor(0,new())) && listener.Stamps().Length==0,
                  "target switch clears frame history");
        }
        catch(Exception ex) { passed=false;Console.WriteLine(ex); }
        finally
        {
            listener.Dispose();
            if(timer!=0)CloseHandle(timer);
            if(hwnd!=0)DestroyWindow(hwnd);
            uint query=listener.QueryProbe();
            Check(query==4201,"private ETW session removed, query="+query);
        }
        return passed?0:1;
    }
}
