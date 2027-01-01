using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
namespace Pulse;
partial class Sample
{
    public long Time;
    internal long PublisherTick; // producer sequence belonging to this exact immutable sample
    public int ForecastSpan;
    public bool ForecastHeld;
    public double ForecastRate=double.NaN;
    internal ulong FrameEpoch, FrameChain, MediaChain;
    public double MediaFps=double.NaN,MediaP99=double.NaN;
    public int MediaPresenterPid;
    public double Fps=double.NaN,Low=double.NaN,P50=double.NaN,P95=double.NaN,P99=double.NaN,PhiStutter=0,Hz=double.NaN,Desktop=double.NaN;
    public int ForegroundPid,FrameCount,Spikes,Severity;
    public int PresentPid, AudioSessionCount, DecodeProcessCount;
    public bool VideoActive, VideoInFocus, OverlayProtected, ActivityReady, AudioEventsAvailable;
    public long AudioGlitches;
    public string VideoEvidence="", GpuActivitySource="";
    public bool ForegroundFrames,Fullscreen,Locked,IsLoadingScreen;
    // A foreground change or expiry can be detected after the frame snapshot
    // was copied. Keep the gap without requiring a full learning baseline.
    internal bool HasCurrentFrames=>ForegroundFrames&&!InvalidContext&&!FrameTimingExpired&&Evidence!=FrameEvidence.ForegroundChanged;
    public string FrameSource="",Backend="",Warning="",Detail="",Problem="";
    public int[] Bins=new int[7];
    // Studio subtracts two of these values and compares another with 95.
    // Rounding each operand to .001 GiB can hide an entire MiB or create a
    // crossing the sampling engine never saw. Leave rounding to the labels.
    [JsonConverter(typeof(MemoryReading))]
    public double Commit=double.NaN,Available=double.NaN,Committed=double.NaN,Limit=double.NaN;
    public double Pool=double.NaN,Forecast=double.NaN,Memory=double.NaN,Total=double.NaN;
}
sealed class MemoryReading : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader r,Type t,JsonSerializerOptions o) =>
        r.TokenType == JsonTokenType.Null ? double.NaN : r.GetDouble();
    public override void Write(Utf8JsonWriter w,double d,JsonSerializerOptions o)
    {
        if(double.IsFinite(d)) w.WriteNumberValue(d); else w.WriteNullValue();
    }
}
sealed class Slot
{
    public string Id="",Style="spark";public int Width=135,Seconds=60;
    public Slot(){}
    public Slot(string id,string style="spark",int width=135){Id=id;Style=style;Width=width;}
}
sealed class Profile
{
    public string Name="",Theme="obsidian-glass";
    // Missing in layouts saved before 4.4.3. Keep the original pair on load.
    public string PillLeft="cpu",PillRight="gpu";
    internal static string PillLabel(string id)=>id switch
    {
        "cpu" or "cpuTemp" or "cpuPower"=>"CPU",
        "gpu" or "gpuTemp" or "gpuPower"=>"GPU",
        "memory"=>"内存", "commit"=>"提交", "available"=>"可用", "vram"=>"显存",
        "fps"=>"FPS", "low"=>"1%L", "p99"=>"P99", "down"=>"↓", "up"=>"↑",
        "ping"=>"A", "proxyPing"=>"B", "battery"=>"电量", "audio"=>"音量", "clock"=>"时钟",
        _=>null
    };
    public string[] Scenes=[];
    public Slot[] Slots=[];
    public float Opacity=-1,Cut=-1,Refraction=-1;
}
sealed class HorizonConfig
{
    public bool Pinned=false,CeilingKiss=true,TopEdgeWheel=true,SingleKeyPeek=true;
    public string PeekKey="ScrollLock"; // "RAlt" | "ScrollLock" | "None"
    public int CapsuleSeconds=4;  // 2..10 (default ~3.5-4s)
    public string Validate()=>PeekKey is "RAlt" or "ScrollLock" or "None"&&CapsuleSeconds is >=2 and <=10?null:"请检查速览键和收起延时";
}
sealed class Settings
{
    public int Revision,Page,Monitor;
    public int DockOffset=-1;
    public bool FullGpu,Lite=false,Auto=true,Dodge=true,Logging=true,Optics,ReduceMotion,GamePassThrough=true;
    public string Direct="",Proxy="",Dock="top";
    public int X,Y;
    public HorizonConfig Horizon=new();
    public BrainConfig Brain=new();
    public Profile[] Profiles=[
        new(){Name="日常",Scenes=["Daily","Media","Compute","Idle"],Slots=[
            new("guard","badge",154),new("fps","stack"),new("cpu"),new("gpu"),new("vram","gauge",125),new("memory","gauge",125),new("drives","stack",140),new("down","stack",150),new("audio","stack",120),new("battery","gauge",120),new("clock","stack",122)]},
        new(){Name="游戏",Scenes=["Competitive","HeavyGame"],Theme="tactical-oled",Slots=[
            new("guard","label",150),new("fps","label"),new("low","label"),new("p99","label"),new("cpu","label",149),new("gpu","label",149),new("vram","label"),new("spikes","label",118),new("mic","label")]},
        new(){Name="网络",Theme="obsidian-glass",Slots=[new("guard","badge",164),new("down","spark",190),new("up","spark",190),new("tun","stack",160),new("ping","stack",168),new("proxyPing","stack",168),new("netTop","stack",205),new("clock","stack")]}
    ];
    public int Choose(Sample s){
        if(Auto)for(int i=0;i<Profiles.Length;i++)if(Profiles[i].Scenes.Contains(s.Scene))return i;
        return Page;
    }
    public string Validate(){
        if(Profiles is not {Length:3}||DockOffset is <-1 or >10000||Page is <0 or >2||Monitor is <0 or >16||Dock is not ("top" or "bottom" or "float" or "taskbar")
            ||Direct==null||Proxy==null||Direct.Length>64||Proxy.Length>100||Horizon==null||Brain==null)return "配置格式不正确";
        foreach(var p in Profiles){
            if(p==null||p.Name is not {Length:>0 and <=16}||p.Scenes==null||p.Scenes.Length>6||p.Scenes.Any(x=>x is not ("Daily" or "Media" or "Compute" or "Idle" or "Competitive" or "HeavyGame"))||
                p.Theme is not ("obsidian-glass" or "porcelain-light" or "tactical-oled" or "industrial" or "ink" or "glass" or "nano" or "crt")||
                p.Slots is not {Length:>=1 and <=18}||!float.IsFinite(p.Opacity)||!float.IsFinite(p.Cut)||!float.IsFinite(p.Refraction)||p.Opacity is <-1 or >1||p.Cut is <-1 or >40||p.Refraction is <-1 or >2)return "布局或主题参数无效";
            if(p.PillLeft==p.PillRight || Profile.PillLabel(p.PillLeft)==null || Profile.PillLabel(p.PillRight)==null)
                return "简洁双栏请选择两项不同的可用指标";
            foreach(var w in p.Slots)if(w==null||w.Id==null||!Catalog.Map.ContainsKey(w.Id)||w.Width is <80 or >320||w.Seconds is <5 or >300||
                w.Style is not ("number" or "label" or "spark" or "stack" or "gauge" or "badge"))return "请检查组件、宽度和时间窗口";
        }
        if(Profiles.SelectMany(x=>x.Scenes).Distinct().Count()!=Profiles.Sum(x=>x.Scenes.Length))return "一个场景只能绑定一个布局";
        return Horizon.Validate()??SensorHub.ValidateTargets(Direct,Proxy)??BrainEngine.Validate(Brain);
    }
}
sealed class Numbers:JsonConverter<double>{
    internal bool Exact {get; init;}
    public override double Read(ref Utf8JsonReader r,Type t,JsonSerializerOptions o)=>r.TokenType==JsonTokenType.Null ? double.NaN : r.GetDouble();
    public override void Write(Utf8JsonWriter w,double d,JsonSerializerOptions o){if(double.IsFinite(d))w.WriteNumberValue(Exact?d:Math.Round(d,3));else w.WriteNullValue();}
}
[JsonSourceGenerationOptions(NumberHandling=JsonNumberHandling.AllowNamedFloatingPointLiterals,IncludeFields=true,PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,Converters=new[]{typeof(Numbers)},GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HorizonConfig))]
[JsonSerializable(typeof(BarSlot[]))]
[JsonSerializable(typeof(Sample))]
[JsonSerializable(typeof(PulseSnapshot))]
[JsonSerializable(typeof(ChargeView))]
[JsonSerializable(typeof(HudReport))]
[JsonSerializable(typeof(BrainConfig))]
[JsonSerializable(typeof(DecisionTrace))]
[JsonSerializable(typeof(DecisionTrace[]))]
[JsonSerializable(typeof(HardwareEvent[]))]
[JsonSerializable(typeof(Dictionary<string,string>))]
internal partial class Json:JsonSerializerContext{}
sealed class MetricRingBuffer
{
    public const int Size=300;
    internal readonly float[] Data=new float[Size];
    int position;
    public int Count{get;private set;}
    public void Push(float v){Data[position]=v;position=(position+1)%Size;if(Count<Size)Count++;}
    public float At(int ago)=>ago<0||ago>=Count?float.NaN:Data[(position+Size-1-ago)%Size];
    public void Clear(){position=Count=0;}
}
sealed class TelemetryBlackboard
{
    public readonly MetricRingBuffer[] Fast=new MetricRingBuffer[Catalog.All.Length],Slow=new MetricRingBuffer[Catalog.All.Length];
    public readonly long[] Times=new long[300],Times5=new long[300];
    // The studio cursor follows insertions, not wall time. Even / odd values
    // identify one-second / five-second rows and survive a timeline reset.
    internal long Cursor {get;private set;}
    internal long Cursor5 {get;private set;}=1;
    // The low three bits describe the decision at the end of the bucket.
    // Independent flags record events seen at any sample, never a five-second mean.
    internal readonly int[] Signals=new int[300],Signals5=new int[300];
    // A limit can change while a graph is frozen. Record the two-operand
    // result at capture time. The 5 s series averages those individual results.
    internal readonly double[] Room=new double[300],Room5=new double[300];
    double roomSum;
    int roomCount;
    internal static double CommitRoom(Sample s) =>
        s.Limit>0 && double.IsFinite(s.Limit) && s.Committed>=0 && s.Committed<=s.Limit ?
            s.Limit-s.Committed : double.NaN;
    int intervalFlags;
    internal static int Signal(Sample s)
    {
        int state=s.CompetitionState switch {
            "idle"=>1, "guarded"=>2,"watching"=>3,"ready"=>4,"active"=>5,"cooldown"=>6,"off"=>7,_=>0
        };
        int scene=s.Scene switch {"Daily"=>1,"Compute"=>2,"Media"=>3,"Competitive"=>4,"HeavyGame"=>5,"Idle"=>6,_=>0};
        return state|(s.PackingCount>0?8:0)|(s.ShieldedCount>0?16:0)|(s.AntiHijackCount>0?32:0)|
            (s.GovernorActive?64:0)|(s.Paused?128:0)|(s.VideoActive?256:0)|(s.AudioGlitch?512:0)|
            (s.ThermalGrade>0?1024:0)|(s.AudioEventsAvailable?2048:0)|(s.Verifying?4096:0)|
            (s.OverlayProtected?8192:0)|(s.Severity>0?16384:0)|(s.Commit>=95?32768:0)|
            (s.GameForeground?65536:0)|(s.Authority=="Active"?131072:0)|(scene<<18)|((s.RuleFlags&32)!=0?1<<21:0)|
            (s.ForegroundFrames&&!s.HasCurrentFrames?1<<22:0)|(s.Evidence==FrameEvidence.DeliveryDelayed?1<<23:0)|
            (s.Evidence is FrameEvidence.EventLoss or FrameEvidence.WindowTruncated?1<<24:0)|(s.IsLoadingScreen?1<<25:0);
    }
    long bucket;
    readonly double[] sums=new double[Catalog.All.Length];readonly int[] counts=new int[Catalog.All.Length];
    public int Index,Index5,Count,Count5;
    internal readonly long[] powerStamps = new long[300];
    internal readonly CpuPowerPoint[] cpuPowerPoints = new CpuPowerPoint[300];
    int oldPid,oldMediaPid; ulong oldMediaChain; bool oldFrames;
    ulong oldFrameEpoch, oldChain;
    public TelemetryBlackboard(){for(int i=0;i<Fast.Length;i++){Fast[i]=new();Slow[i]=new();}}
    void ClearChannel(int i){
        Fast[i].Clear();Slow[i].Clear();counts[i]=0;sums[i]=0;
    }
    void ResetTimeline(){
        // A corrected wall clock must not put samples from the future in the
        // new graph, including the unfinished bucket. Slots are gated by Count.
        Index=Index5=Count=Count5=0;
        bucket=0;intervalFlags=roomCount=0;roomSum=0;
        oldPid=oldMediaPid=0;oldFrameEpoch=oldChain=oldMediaChain=0;oldFrames=false;
        for(int i=0;i<Fast.Length;i++)ClearChannel(i);
    }
    void CheckDuplicateSource(Sample s){
        // Keep the first complete row for a timestamp. Explicit changes of
        // owner still invalidate pacing. Missing evidence alone is not a switch.
        bool front=oldPid>0&&s.ForegroundPid>0&&oldPid!=s.ForegroundPid ||
            oldFrameEpoch!=0&&s.FrameEpoch!=0&&oldFrameEpoch!=s.FrameEpoch ||
            oldChain!=0&&s.FrameChain!=0&&oldChain!=s.FrameChain;
        bool media=oldMediaPid>0&&s.MediaPresenterPid>0&&(oldMediaPid!=s.MediaPresenterPid ||
            oldMediaChain!=0&&s.MediaChain!=0&&oldMediaChain!=s.MediaChain);
        if(!front&&!media)return;
        for(int i=0;i<Fast.Length;i++)
            if(front&&Catalog.All[i].Frame||media&&Catalog.All[i].MediaFrame)ClearChannel(i);
    }
    public void Push(Sample s){
        if(Count>0){
            long previous=Times[(Index+Times.Length-1)%Times.Length];
            if(s.Time<previous)ResetTimeline();
            else if(s.Time==previous){CheckDuplicateSource(s);return;}
        }
        long b=s.Time/5000;
        bool flush=Count>0&&b!=bucket;
        if(flush){
            Cursor5+=2;
            Times5[Index5]=bucket*5000;
            Signals5[Index5]=intervalFlags;
            Room5[Index5]=roomCount==0 ? double.NaN : roomSum/roomCount;
            roomSum=0;roomCount=0;
            Index5=(Index5+1)%300;Count5=Math.Min(300,Count5+1);
            intervalFlags=0;
        }
        // Status and scene are last-sample values. All other flags denote occurrence.
        int signal=Signal(s);
        Signals[Index]=signal;
        double room=Room[Index]=CommitRoom(s);
        if(double.IsFinite(room)){roomSum+=room;roomCount++;}
        intervalFlags=signal|(intervalFlags & ~(7|(7<<18)));
        powerStamps[Index]=s.GpuPowerStamp;
        cpuPowerPoints[Index]=s.PowerPoint(s.Time);
        Cursor+=2;
        Times[Index]=s.Time;Index=(Index+1)%300;Count=Math.Min(300,Count+1);
        for(int i=0;i<Fast.Length;i++){
            var m=Catalog.All[i];
            if(flush){Slow[i].Push(counts[i]==0?float.NaN:(float)(sums[i]/counts[i]));counts[i]=0;sums[i]=0;}
            if(m.Frame&&(s.ForegroundFrames!=oldFrames||s.ForegroundFrames&&(oldPid!=s.ForegroundPid||oldFrameEpoch!=s.FrameEpoch||oldChain!=s.FrameChain)))ClearChannel(i);
            if(m.MediaFrame&&s.MediaPresenterPid>0&&oldMediaPid>0&&(oldMediaPid!=s.MediaPresenterPid||oldMediaChain!=s.MediaChain))
                ClearChannel(i);
            float n=m.Frame&&!s.HasCurrentFrames?float.NaN:(float)m.Get(s);Fast[i].Push(n);
            if(float.IsFinite(n)){counts[i]++;sums[i]+=n;}
        }
        if(s.MediaPresenterPid>0){oldMediaPid=s.MediaPresenterPid;oldMediaChain=s.MediaChain;}
        oldFrames=s.ForegroundFrames;oldPid=s.ForegroundPid;oldFrameEpoch=s.FrameEpoch;oldChain=s.FrameChain;bucket=b;
    }
    public void Write(Utf8JsonWriter w,bool five){
        var time=five?Times5:Times;int idx=five?Index5:Index,n=five?Count5:Count;
        w.WriteStartObject();w.WriteStartArray("time");for(int j=n;j>0;j--)w.WriteNumberValue(time[(300+idx-j)%300]);w.WriteEndArray();
        if(!five){
            w.WriteStartArray("cpuPowerStamp");
            for(int j=n;j>0;j--)w.WriteNumberValue(cpuPowerPoints[(300+idx-j)%300].Stamp);
            w.WriteEndArray();
            w.WriteStartArray("cpuPowerWindowMs");
            for(int j=n;j>0;j--)w.WriteNumberValue(cpuPowerPoints[(300+idx-j)%300].WindowMs);
            w.WriteEndArray();
            w.WriteStartArray("cpuPowerSource");
            for(int j=n;j>0;j--)w.WriteStringValue(cpuPowerPoints[(300+idx-j)%300].Source);
            w.WriteEndArray();
            w.WriteStartArray("gpuPowerStamp");
            for(int j=n;j>0;j--)w.WriteNumberValue(powerStamps[(300+idx-j)%300]);
            w.WriteEndArray();
        }
        w.WriteStartArray("room");
        for(int j=n;j>0;j--){
            double room=(five?Room5:Room)[(300+idx-j)%300];
            if(double.IsFinite(room))w.WriteNumberValue(room);else w.WriteNullValue();
        }
        w.WriteEndArray();
        w.WriteStartArray("signals");
        for(int j=n;j>0;j--)w.WriteNumberValue((five?Signals5:Signals)[(300+idx-j)%300]);
        w.WriteEndArray();
        for(int i=0;i<Fast.Length;i++){
            var series=(five?Slow:Fast)[i];w.WriteStartArray(Catalog.All[i].Id);
            for(int j=n-1;j>=0;j--){var v=series.At(j);if(float.IsFinite(v))w.WriteNumberValue(Math.Round(v,2));else w.WriteNullValue();}
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }
}
