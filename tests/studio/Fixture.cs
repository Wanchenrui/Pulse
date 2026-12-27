using System.Text.Json;

namespace Pulse;

// A synthetic parent for headless Studio regression. It links the production
// HTTP server, serializer, wire protocol, layout model and rule validation.
// No production mutex, sensors, desktop windows, app settings or updater.
static unsafe class App
{
    internal static string Root => AppContext.BaseDirectory;
    internal static string Data = Path.Combine(Root, "test-data");
    internal static bool Testing => true;
    internal static bool Ending;
    internal static object Gate = new();
    internal static Settings Config = new();
    internal static SeqLockBus Bus = new();
    internal static TelemetryBlackboard Board = new();
    internal static Sample Latest = new();
    internal static HardwareEvent[] Events = [];
    internal static GameHistory LastGame = new();
    internal static string ErrorText = "";
    internal static long TickCount, TotalCpu;
    static bool paused;
    static int feedback, learned=3, player=1003;
    static string target = "sample-worker.exe";
    static readonly string targetId = Guid.NewGuid().ToString("N");
    static readonly Random random = new(3);
    static DateTimeOffset start;

    internal static void Wake() { }
    internal static void Command(string command)
    {
        if (command == "resetlearn") learned=0;
        else paused=command=="undo";
    }
    internal static void Error(string label, Exception e) =>
        File.AppendAllText(Path.Combine(Data, "errors.log"), label + ": " + e + Environment.NewLine);
    internal static void ReportStutter() { feedback++; paused = true; }
    internal static void ProtectLastTarget(string expected) { if (expected == targetId) { target = ""; paused = true; } }
    internal static DecisionTrace[] History() => [
        new() { Time=start.AddSeconds(5), Scene="Media", Rule="USER_CONTEXT", Action="卡顿时段回看",
            Result="模拟数据 · 仅用于核对回看界面", Evidence=["合成的播放停顿与负载变化。没有改变进程状态。"],
            Replay=new FeedbackReplay {Version=1, MediaGap=[11508,2920],ForegroundGap=[517,6410],
                Points=Enumerable.Range(0,15).Select(i=>new int[]{
                    14500-1000*i, i is 3 or 4 ? -1 : 166+(i*7%16),129+(i*31%155),
                    375+(i*61%282),208+(i*17%102),573+i,3000+i*26,
                    i==0?-1:0,i==0?-1:0,2|4|8|16,0
                }).ToArray()} },
        new() { Time=start, Scene="Media", Rule="WATCH", Action="保护音视频", Result="没有可确认的算力竞争，保持当前状态",
            Target="sample-worker.exe", DryRun=true, Evidence=["检测到视频解码和音频活动", "模拟观测中未发现持续卡顿"] },
        new() { Time=start.AddMinutes(-3), Scene="Daily", Rule="TEST", Action="结束观察", Result="前台切换，未计入学习",
            Evidence=["前台窗口变化"] },
        new() { Time=start.AddMinutes(-5), Scene="Daily", Rule="USER_CONTEXT", Action="卡顿时段回看",
            Result="模拟数据 · 部分信号缺测", Replay=new FeedbackReplay{Version=1,Points=[[130,-1,-1,-1,220,560,360,-1,-1,0,0]]} }
    ];
    internal static string Save(Settings c)
    {
        if (c.Revision != Config.Revision) return "请重新载入";
        var err = c.Validate();
        if (err != null) return err;
        c.Revision++;
        File.WriteAllText(Path.Combine(Data, "layout.json"), JsonSerializer.Serialize(c, Json.Default.Settings));
        Config = c;
        return null;
    }

    static void Tick(int i, long t)
    {
        var wave = Math.Cos(i / 10.0) + Math.Sin(i / 19.0);
        var s = new Sample
        {
            Time=t, Cpu=28+wave*5+random.NextDouble()*10+(i%38==0?20:0),
            PCore=45+wave*8+random.NextDouble()*11, ECore=18+Math.Cos(i/5.0)*6+random.NextDouble()*8,
            CpuTemp=46+wave*2, CpuPower=59+random.NextDouble()*12, CpuMHz=5480+random.Next(120),
            CpuSource="模拟封装传感器", CpuClockSource="模拟频率", CpuStamp=t-200, Dpc=.4+random.NextDouble()*.75,
            Gpu=49+Math.Cos(i/4.0)*5+Math.Sin(i/15.0)*8+random.NextDouble()*5,
            GpuTemp=52+Math.Sin(i/15.0)*1.5, GpuPower=122+random.NextDouble()*20, GpuPowerStamp=t-700,
            GpuPowerAgeMs=700, GpuMHz=2580, MemMHz=13500, VramUsed=6.2+wave*.55, VramTotal=12,
            VramTemp=62+wave*1.5, GpuSource="模拟显卡数据", NvEnc=0, NvDec=6+random.NextDouble()*3, Fan=35, FanRpm=1003,
            Memory=64.5+wave*3+random.NextDouble(), Commit=58.8+Math.Sin(i/42.0)*4+random.NextDouble()*.8,
            Available=11.2, Total=32, Limit=47, Committed=27.2, Pool=832,
            Fps=235+wave*3+random.NextDouble()*4, Low=162+random.NextDouble()*23,
            P50=4.1, P95=5.9, P99=6.2+random.NextDouble()*.8+(i%43==0?8:0),
            FrameSource="前台提交", ForegroundFrames=true, FrameCount=625, Backend="内置模拟数据",
            Spikes=i%43==0?1:0, Hz=240, Bins=[300,230,62,22,5,3,3],
            MediaPresenterPid=player, MediaChain=2, MediaFps=player>0?59+wave*.18:double.NaN,
            MediaP99=player>0?18.8+wave*.6:double.NaN,
            ForegroundPid=1000, FrameEpoch=1, FrameChain=1, Audio="默认设备", AudioMuted=0,
            Volume=32, AudioPeak=28, MicMuted=1, Battery=93,
            Down=7200+wave*350+random.NextDouble()*1800, Up=320+random.NextDouble()*200,
            Ping=28+random.Next(5), ProxyPing=52+random.Next(7), Loss=0, ProxyLoss=0,
            DiskCount=2, Disk1Label="D/W", Disk2Label="F", Disk1Temp=40+wave, Disk2Temp=42+wave, Disk1Read=12+random.NextDouble()*4,
            Disk2Read=18+random.NextDouble()*8, Disk1Write=random.NextDouble()*3, Disk2Write=random.NextDouble()*2,
            Disk1Ms=.6, Disk2Ms=.9, Disk1Life=96, Disk2Life=99, Workers=3, WorkerCores=1.25, WorkerMiB=1300,
            TopCpu="sample-worker.exe", TopCpuPct=6.2, BrainStatus=paused?"已暂停让路":"前台流畅",
            VideoActive=true, OverlayProtected=true, ActivityReady=true, AudioEventsAvailable=true, VideoInFocus=false, VideoEvidence="模拟后台播放，检测到解码与音频活动。", AudioSessionCount=2, DecodeProcessCount=1, Scene="Media", SceneName="视频播放 · 模拟数据", SceneReason="检测到解码与音频活动", Paused=paused,
            BrainDetail="当前任务运行平稳，保留后台任务的全部算力。", LearningTarget=target, LearningTargetId=target.Length>0?targetId:"",
            LearningStage="观察中", LearningReason="未检测到持续的算力竞争，保留后台算力。", LearningOutcome=learned>0?"当前证据不足，继续收集可比较的样本。":"等待稳定的对照数据。",
            NegativeFeedback=feedback, LearnedWindows=learned
        };
        var fp = new FastTelemetryPlane {CoreCount=28, P50Ms=4.1f, P95Ms=5.9f, Evidence=FrameEvidence.Valid};
        for (int k=0;k<28;k++)
        {
            fp.CoreEfficiencyClass[k]=(byte)(k<16?1:0);
            fp.CoreLoads[k]=(float)(k<16 ? random.Next(18,92) : random.Next(2,45));
        }
        Bus.Plane1Fast.Publish(in fp);
        lock (Gate) { Latest=s; Board.Push(s); TickCount++; TotalCpu+=8000; }
    }

    static int Main(string[] args)
    {
        if (args.Length > 1 && args[0] == "--studio" && args.Contains("--test")) return Studio.Serve(args);
        if (args.Length != 1 || args[0] != "--fixture") return 2;
        Directory.CreateDirectory(Data);
        ThemeStore.RefreshManifests();
        start=DateTimeOffset.Now;
        Events=[new() {Time=start.AddHours(-5).ToUnixTimeMilliseconds(), Id=17, Record=1, Source="WHEA-Logger", Device="示例 PCIe 根端口"},
                new() {Time=start.AddDays(-1).ToUnixTimeMilliseconds(), Id=4101, Record=2, Source="Display"}];
        if (Save(Config)!=null) return 3;
        Studio.OpenUpdates();
        bool seen=false;
        for (int i=1;i<=300;i++)
        {
            Thread.Sleep(1000);
            var open=File.Exists(Path.Combine(Data,"test-url"));
            if (seen && !open || File.Exists(Path.Combine(Data, "fixture-stop"))) break;
            seen|=open;
            // First let the browser connect to a genuinely uninitialized HUD.
            if (TickCount==0)
            {
                string marker=Path.Combine(Data, "first-sample");
                if (!File.Exists(marker)) continue;
                File.Delete(marker);
                long at=DateTimeOffset.Now.ToUnixTimeMilliseconds();
                for (int k=-1500;k<0;k++) Tick(k,at+k*1000L);
            }
            string navigation = Path.Combine(Data, "open-updates");
            if (File.Exists(navigation))
            {
                File.Delete(navigation);
                Studio.OpenUpdates();
            }
            foreach (string action in new[] { "pause-media", "switch-media" })
            {
                string request = Path.Combine(Data, action);
                if (!File.Exists(request)) continue;
                File.Delete(request);
                player = action == "pause-media" ? 0 : 1004;
            }
            Tick(i, DateTimeOffset.Now.ToUnixTimeMilliseconds());
        }
        Ending=true;
        Studio.Close();
        return 0;
    }
}

sealed class HardwareEvent
{
    public long Time, Record;
    public int Id, Level;
    public string Source="", Device="", Bus="", Children="", Status="", StopCode="";
}

static class Shell
{
    internal static int MonitorCount=>2;
    internal static string StudioOverlay=>"visible";
    internal static int DesktopWidth(int i)=>i==0?2048:1152;
    internal static void StudioNotice() { }
}

static class BrainEngine { internal static string Validate(BrainConfig c)=>RuleBook.Validate(c); }
static class SensorHub { internal static string ValidateTargets(string direct,string proxy)=>null; }
sealed class BrainAudit { internal static TracePoint Point(Sample s)=>new(); internal void Add(string rule,string action,string result,bool dry,string[] evidence, TracePoint before=null) { } }
sealed class OsCapabilities
{
    internal static OsCapabilities Current=new();
    internal bool IsWin11=>true;
    internal bool SupportsSystemBackdrop=>false;
    internal int LogicalProcessorCount=>28;
    internal int BuildNumber=>26300;
}
sealed class GameHistory
{
    internal string Encode(bool logged)
    {
        using var buffer=new MemoryStream();
        using(var w=new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("samples",App.Board.Count); w.WriteBoolean("game",true);
            w.WritePropertyName("series"); App.Board.Write(w,false);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
    internal static string Fallback()=>"{\"samples\":0}";
}

static class Archive
{
    internal static string Replay(long stamp)
    {
        var times=new TelemetryBlackboard();
        for(int k=-60;k<=18;k++) times.Push(new Sample {Time=stamp+k*10000L+5000, CpuTemp=52+Math.Sin(k), Cpu=32, GpuTemp=58});
        using var buffer=new MemoryStream();
        using(var w=new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("samples",times.Count); w.WriteNumber("stamp",stamp);
            w.WriteString("source","模拟"); w.WritePropertyName("series"); times.Write(w,false);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}

// No network or installation code. State transitions only.
static class UpdateService
{
    static string state="available";
    static long actionAt;
    internal static string Get()
    {
        long elapsed=Environment.TickCount64-actionAt;
        if(state=="checking" && elapsed>=700) state="available";
        if(state=="downloading" && elapsed>=2500) state="error";
        string message=state switch
        {
            "checking"=>"正在检查模拟版本", "available"=>"有新版本", "downloading"=>"模拟下载中",
            "error"=>"模拟下载未通过校验，当前版本未更改。", _=>"检查发布版本"
        };
        int progress=state=="downloading"?(int)(elapsed/28):0;
        return "{\"enabled\":true,\"canInstall\":"+(App.TickCount>0?"true":"false")+
            ",\"current\":\"4.0.0\",\"latest\":\"4.1.0\",\"state\":\""+state+
            "\",\"progress\":"+progress+",\"message\":\""+message+
            "\",\"notes\":\"示例版本说明\\n<测试文本>\",\"url\":\"https://github.com/Wanchenrui/Pulse/releases\"}";
    }
    internal static string Check() { state="checking";actionAt=Environment.TickCount64;return Get(); }
    internal static string Cancel()
    {
        if(state=="downloading")state="available";
        return Get();
    }
    internal static string Install(string expectedVersion)
    {
        if (expectedVersion != "4.1.0") throw new InvalidOperationException("Incorrect release");
        state="downloading"; actionAt=Environment.TickCount64; return Get();
    }
}

sealed class HudBladeFrame { }

sealed class PulseSnapshot { }
sealed class HudReport { }

static class ThermalPolicy { internal static bool ValidPackage(Sample s, long now)=>s.CpuStamp>0; }
static class LearningWindow { internal static bool HasTiming(Sample s)=>s.ComparableFrames; }
