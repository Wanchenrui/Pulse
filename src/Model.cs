using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
namespace Pulse;
partial class Sample
{
    public long Time;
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
    public string FrameSource="",Backend="",Warning="",Detail="",Problem="";
    public int[] Bins=new int[7];
    public double Commit=double.NaN,Pool=double.NaN,Forecast=double.NaN,Memory=double.NaN;
    public double Total=double.NaN,Available=double.NaN,Committed=double.NaN,Limit=double.NaN;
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
    public string[] Scenes=[];
    public Slot[] Slots=[];
    public float Opacity=-1,Cut=-1,Refraction=-1;
}
sealed class HorizonConfig
{
    public bool Pinned=false,CeilingKiss=true,TopEdgeWheel=true,SingleKeyPeek=true;
    public string PeekKey="ScrollLock"; // "RAlt" | "ScrollLock" | "None"
    public int CapsuleSeconds=4;  // 2..10 (default ~3.5-4s)
    public string Validate()=>PeekKey is "RAlt" or "ScrollLock" or "None"&&CapsuleSeconds is >=2 and <=10?null:"灵犀交互配置无效";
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
            foreach(var w in p.Slots)if(w==null||w.Id==null||!Catalog.Map.ContainsKey(w.Id)||w.Width is <80 or >320||w.Seconds is <5 or >300||
                w.Style is not ("number" or "label" or "spark" or "stack" or "gauge" or "badge"))return "请检查组件、宽度和时间窗口";
        }
        if(Profiles.SelectMany(x=>x.Scenes).Distinct().Count()!=Profiles.Sum(x=>x.Scenes.Length))return "一个场景只能绑定一个布局";
        return Horizon.Validate()??SensorHub.ValidateTargets(Direct,Proxy)??BrainEngine.Validate(Brain);
    }
}
sealed class Numbers:JsonConverter<double>{
    public override double Read(ref Utf8JsonReader r,Type t,JsonSerializerOptions o)=>r.TokenType==JsonTokenType.Null ? double.NaN : r.GetDouble();
    public override void Write(Utf8JsonWriter w,double d,JsonSerializerOptions o){if(double.IsFinite(d))w.WriteNumberValue(Math.Round(d,3));else w.WriteNullValue();}
}
[JsonSourceGenerationOptions(NumberHandling=JsonNumberHandling.AllowNamedFloatingPointLiterals,IncludeFields=true,PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,Converters=new[]{typeof(Numbers)},GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HorizonConfig))]
[JsonSerializable(typeof(BarSlot[]))]
[JsonSerializable(typeof(Sample))]
[JsonSerializable(typeof(PulseSnapshot))]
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
    long bucket;
    readonly double[] sums=new double[Catalog.All.Length];readonly int[] counts=new int[Catalog.All.Length];
    public int Index,Index5,Count,Count5;
    internal readonly long[] powerStamps = new long[300];
    int oldPid,oldMediaPid; ulong oldMediaChain; bool oldFrames;
    ulong oldFrameEpoch, oldChain;
    public TelemetryBlackboard(){for(int i=0;i<Fast.Length;i++){Fast[i]=new();Slow[i]=new();}}
    public void Push(Sample s){
        long b=s.Time/5000;
        bool flush=bucket!=0&&b!=bucket;
        if(flush){Times5[Index5]=bucket*5000;Index5=(Index5+1)%300;Count5=Math.Min(300,Count5+1);}
        powerStamps[Index]=s.GpuPowerStamp;
        Times[Index]=s.Time;Index=(Index+1)%300;Count=Math.Min(300,Count+1);
        for(int i=0;i<Fast.Length;i++){
            var m=Catalog.All[i];
            if(flush){Slow[i].Push(counts[i]==0?float.NaN:(float)(sums[i]/counts[i]));counts[i]=0;sums[i]=0;}
            if(m.Frame&&(s.ForegroundFrames!=oldFrames||s.ForegroundFrames&&(oldPid!=s.ForegroundPid||oldFrameEpoch!=s.FrameEpoch||oldChain!=s.FrameChain))){Fast[i].Clear();Slow[i].Clear();counts[i]=0;sums[i]=0;}
            if(m.MediaFrame&&s.MediaPresenterPid>0&&oldMediaPid>0&&(oldMediaPid!=s.MediaPresenterPid||oldMediaChain!=s.MediaChain))
            {Fast[i].Clear();Slow[i].Clear();counts[i]=0;sums[i]=0;}
            float n=(float)m.Get(s);Fast[i].Push(n);
            if(float.IsFinite(n)){counts[i]++;sums[i]+=n;}
        }
        if(s.MediaPresenterPid>0){oldMediaPid=s.MediaPresenterPid;oldMediaChain=s.MediaChain;}
        oldFrames=s.ForegroundFrames;oldPid=s.ForegroundPid;oldFrameEpoch=s.FrameEpoch;oldChain=s.FrameChain;bucket=b;
    }
    public void Write(Utf8JsonWriter w,bool five){
        var time=five?Times5:Times;int idx=five?Index5:Index,n=five?Count5:Count;
        w.WriteStartObject();w.WriteStartArray("time");for(int j=n;j>0;j--)w.WriteNumberValue(time[(300+idx-j)%300]);w.WriteEndArray();
        if(!five){
            w.WriteStartArray("gpuPowerStamp");
            for(int j=n;j>0;j--)w.WriteNumberValue(powerStamps[(300+idx-j)%300]);
            w.WriteEndArray();
        }
        for(int i=0;i<Fast.Length;i++){
            var series=(five?Slow:Fast)[i];w.WriteStartArray(Catalog.All[i].Id);
            for(int j=n-1;j>=0;j--){var v=series.At(j);if(float.IsFinite(v))w.WriteNumberValue(Math.Round(v,2));else w.WriteNullValue();}
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }
}
