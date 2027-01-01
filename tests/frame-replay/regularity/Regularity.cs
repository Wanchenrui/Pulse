#nullable enable
using System.Diagnostics;
using System.Globalization;
namespace Pulse;

// No production source is changed. Every column here is a post-comparison
// diagnostic using only already observed, same-source, three-second captures.
internal static class Regularity
{
    static readonly ContextIdentity C = new(157,100000,10,150,ThermalStage.Normal,true,false,201,100100);
    static readonly CandidateLoad Load = new(new Guid("00000000-0000-0000-0000-000000000001"),4,2,123456);
    static readonly double[] times = new double[8192], scratch = new double[2048];
    static readonly int[] targets = [59,60,61,109,119,120,121,144,239,240,241];
    static readonly int[] reductions = [5,7,9,11];
    static readonly int[] jitters = [0,25,50,100,150,200];
    static int Generate(string scenario, int target, int reduction, int jitter, int seed)
    {
        if (scenario is "exact109" or "exact116") return Cadence.Capped(times,seed,target);
        if (scenario.StartsWith("raw_")) return FrameReplay.Generate(times,scenario[4..],seed);
        Random random = new(3209+76947*seed);
        times[0]=-4000;
        int i=0;
        double previous=0;
        while(times[i]<15000)
        {
            double start=times[i], f=2*random.NextDouble()-1;
            bool post=start>=5000;
            double targetMs=1000d/target;
            double dt=post?targetMs:targetMs/(1-reduction/100d);
            double spread=post?jitter/10000d:.042;
            switch(scenario)
            {
                case "oldCapChange": spread=jitter/10000d; break;
                case "priorCap":
                    if(start<1200){dt=targetMs;spread=jitter/10000d;}
                    break;
                case "stillLocked": dt=targetMs; spread=jitter/10000d; break;
                case "naturalGain": spread=.042; break;
                case "quiet": dt=targetMs; spread=.042; break;
                case "tailOnly":
                    spread=jitter/10000d;
                    dt=targetMs*(1+((i%25) switch { 0=>post ? .12 : .40, 1=>post ? -.12 : -.40,_=>0 }));
                    break;
                case "smootherOnly": dt=targetMs; break;
                case "lessJitter": spread=post ? .021 : .042; break;
                case "boundedClock":
                    // Absolute timing uncertainty in ms. Same jitter read at
                    // 60/120/240 Hz does not produce equal relative dispersion.
                    if(post)spread=(jitter/1000d)/targetMs;
                    break;
                case "correlated":
                    if(i>0 && random.NextDouble()<.65)f=previous;
                    previous=f;
                    break;
                case "alternating":
                    if(post)f=i%2==0 ? 1:-1;
                    break;
                case "lowerVariation":
                    // The same absolute target can be reached without any
                    // cap change, just a smoother workload and higher capacity.
                    if(post)spread=jitter/10000d;
                    else spread=.01+target/15000d;
                    break;
                case "sameJitter":
                    spread=.01+target/15000d;
                    break;
                case "tailP99":
                    // Stable pacing except for occasional delayed frames.
                    spread=.001;
                    if(i%50==0)dt+=post ? .3*targetMs : .8*targetMs;
                    break;
            }
            dt*=1+spread*f;
            if(scenario=="edge"&&start<4500&&start+dt>=4500)dt+=targetMs*(1.8+seed%14*.1);
            times[++i]=start+dt;
        }
        return i+1;
    }
    readonly record struct P(double Fps, double P50, double Width, long Start,long Published)
    {
        public P(Sample s):this(s.Fps,s.P50,s.P95-s.P50,s.FrameSampleQpc,s.FramePublishQpc){}
        internal double Relative => Width/P50;
        internal bool After(in P p) => Start-p.Published >=3*Stopwatch.Frequency;
    }
    static void Check(string scenario,int target,int reduction,int jitter,int seed,int phase,int count)
    {
        var s=new Sample { ForegroundPid=C.Pid,ForegroundFrames=true,GameForeground=true,
            FrameEpoch=C.Epoch,FrameChain=C.Chain,PresentPid=C.Presenter,Evidence=FrameEvidence.Valid,
            PCore=76,ECore=49,Cpu=57,Gpu=48,Commit=59,WorkerCores=4,Down=700 };
        var w=new LearningWindow();
        var guard=new ComparisonGuard();
        Span<P> points=stackalloc P[16];
        bool lost=false;
        double initial=double.NaN;
        string result="missing";
        for(int t=1;t<=15;t++)
        {
            int? age=phase switch {1=>150,2=>500,3=>(seed*1987+t*101)%601,4=>t%2==0?10:510,_=>null};
            FrameReplay.Capture(s,times,count,scratch,seed,t,age);
            points[t]=new P(s);
            if(result!="missing") continue;
            long now=s.ActivityStamp;
            if(t>5 && LearningWindow.Severe(initial,s)){result="severe";continue;}
            bool running=w.Evaluating;
            bool done=w.Tick(s,C,t<=5?default:Load,now,true,out var r);
            if(t==5)
            {
                if(!w.Begin(LearningAction.Yield,s,C,Load,now)) {result="pre";continue;}
                initial=LearningWindow.Tail(s);
                guard.Arm(s,now);
            }
            if(t<=5)continue;
            lost|=running&&!done&&!w.Evaluating;
            if(guard.StopReason(s,now,true,lost).Length!=0)
            {
                if(done)throw new Exception("conflicting decisions");
                result="guard";continue;
            }
            if(done)result=r.Reward<=-.08?"negative":r.Weight>=.50 && r.Reward>.04?"positive":"other";
        }
        if(result=="missing")throw new Exception("unresolved");
        if(!points[5].After(points[1]) || !points[9].After(points[5]) || !points[15].After(points[9]))
            throw new Exception("overlapping endpoints");
        double preMin=Math.Min(points[1].Relative,points[5].Relative);
        double beforeMs=Math.Min(points[1].P50,points[5].P50);
        double beforeFps=Math.Max(points[1].Fps,points[5].Fps);
        double postMax=0,maxWidth=0,afterMs=0,afterFps=double.MaxValue;
        for(int t=9;t<=15;t++)
        {
            postMax=Math.Max(postMax,points[t].Relative);
            maxWidth=Math.Max(maxWidth,points[t].Width);
            afterMs=Math.Max(afterMs,points[t].P50);
            afterFps=Math.Min(afterFps,points[t].Fps);
        }
        // Paths are defined before looking at any output; named targets are
        // deliberately absent from the tests. Ratios use the 4% action floor.
        bool moved=afterMs<beforeMs*.96 && afterFps*.96>beforeFps;
        bool measurable=preMin>1e-5;
        bool exact=moved && measurable && maxWidth<=2000d/Stopwatch.Frequency+1e-5;
        bool half=moved && measurable && postMax<preMin*.5;
        bool narrow=half && postMax<.01;
        bool separated=moved && measurable && postMax<preMin;
        Console.WriteLine($"{scenario},{target},{reduction},{jitter},{seed},{phase},{result},{(moved?1:0)},{(exact?1:0)},{(half?1:0)},{(narrow?1:0)},{(separated?1:0)},{preMin:F6},{postMax:F6}");
    }
    static void Main(string[] args)
    {
        CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
        using var file=new StreamWriter(args[3]);
        Console.SetOut(file);
        int n=int.Parse(args[0]),offset=int.Parse(args[1]);
        Console.WriteLine("scenario,target,reduction,jitter,seed,phase,result,moved,exact,half,narrow,separated,preMin,postMax");
        void Series(string name, int target,int reduction,int jitter,int begin,int size,int phases)
        {
            for(int k=begin;k<begin+size;k++)
            {
                int count=Generate(name,target,reduction,jitter,k);
                for(int phase=0;phase<phases;phase++) Check(name,target,reduction,jitter,k,phase,count);
            }
        }
        if(args[2]=="caps")
        {
            foreach(int target in targets)foreach(int gain in reductions)foreach(int j in jitters)
                foreach(string name in new[]{"capOrRegained","edge","oldCapChange","priorCap"})
                    Series(name,target,gain,j,offset,n,5);
        }
        if(args[2]=="controls")
        {
            foreach(int target in targets)
            {
                foreach(int gain in reductions)
                    foreach(string name in new[]{"naturalGain","lessJitter"})
                        Series(name,target,gain,420,offset,n,5);
                foreach(int j in jitters)
                    foreach(string name in new[]{"stillLocked","tailOnly","smootherOnly"})
                        Series(name,target,0,j,offset,n,5);
                Series("quiet",target,0,420,offset,n,5);
            }
        }
        if(args[2]=="exact")
        {
            Series("exact109",109,0,0,0,1200,1);
            Series("exact116",116,0,0,0,1200,1);
            foreach(string name in new[]{"improve","worse","sparse","sparseGain","packets","packetsGain","ramp","highJitter","tail4","predictable"})
                Series("raw_"+name,100,0,420,0,1200,1);
        }
        if(args[2]=="holdout")
        {
            foreach(int target in new[]{59,60,61,109,120,239,240,241})
                foreach(int gain in new[]{6,8,10})
                    foreach(int j in new[]{25,75,125,175})
                        foreach(string name in new[]{"boundedClock","correlated","alternating","lowerVariation"})
                            Series(name,target,gain,j,offset,n,5);
            foreach(int target in targets)
            {
                foreach(int gain in new[]{6,8,10}) Series("sameJitter",target,gain,0,offset,n,5);
                Series("tailP99",target,0,0,offset,n,5);
            }
        }
    }
}
