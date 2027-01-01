using System.Text.Json;
#if STUDIO_DEMO
using System.Diagnostics;
using System.Runtime.InteropServices;
#endif

namespace Pulse;

// A synthetic parent for headless Studio regression. It links the production
// HTTP server, serializer, wire protocol, layout model and rule validation.
// No production mutex, sensors, desktop windows, app settings or updater.
static unsafe class App
{
#if STUDIO_DEMO
    // The parent stores only StudioView. Controller.Serve writes its one-time
    // loopback URL in a different, private test-data directory for each run.
    internal static string Data = Path.Combine(AppContext.BaseDirectory, "demo-data");
    internal static string Root { get; private set; }
    internal static string Channel => ".Demo";
#else
    internal static string Root => AppContext.BaseDirectory;
    internal static string Data = Path.Combine(Root, "test-data");
    internal static string Channel => ".Fixture";
#endif
    internal static bool Testing => true;
    internal static bool OwnSession => false;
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
#if STUDIO_DEMO
    internal static void Error(string label, Exception e) => ErrorText = label + "失败";
#else
    internal static void Error(string label, Exception e) =>
        File.AppendAllText(Path.Combine(Data, "errors.log"), label + ": " + e + Environment.NewLine);
#endif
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
#if !STUDIO_DEMO
        File.WriteAllText(Path.Combine(Data, "layout.json"), JsonSerializer.Serialize(c, Json.Default.Settings));
#endif
        Config = c;
        return null;
    }

    // Build overlapping three-second windows from one interval stream.
    // Reuse only the static production statistic. Never start an ETW listener.
    static readonly Queue<(double End, double Interval)> frames = new();
    static readonly Random pacing = new(313);
    static readonly double[] times = new double[2048];
    static double endMs, presentedMs;
    static void FillPacing(Sample s, int tick)
    {
        endMs += 1000;
        var baseMs = 4.09 + .072 * Math.Sin(tick / 10.0) - .06 * Math.Cos(tick / 17.0);
        for (int k = 0; presentedMs < endMs; k++)
        {
            double ms = baseMs + (pacing.NextDouble() - .5) * 1.72;
            if (pacing.NextDouble() < .065) ms += 1.5 + pacing.NextDouble() * .32;
            // The worst single pause and the highest P99 are distinct events.
            if (tick is -237 or -84 or -35 && k is >= 64 and <= 73)
                ms = (tick == -84 ? 13.5 : 10.0) + pacing.NextDouble() * 2;
            if (tick is -183 or -105 or -62 && k == 96)
                ms = tick == -105 ? 176 : 35;
            presentedMs += ms;
            frames.Enqueue((presentedMs, ms));
        }
        while (frames.TryPeek(out var old) && old.End <= endMs - 3000)
            frames.Dequeue();
        double total = 0;
        int n = 0;
        foreach (var f in frames)
        {
            if (f.End > endMs) break;
            times[n++] = f.Interval;
            total += f.Interval;
        }
        s.FrameCount = n;
        s.Fps = 1000 * n / total;
        PresentListener.PacingFromIntervals(times, n, out s.Spikes, out s.P50, out s.P95,
            out s.P99, out s.Low, out s.PhiStutter, s.Bins);
    }

    static void Tick(int i, long t)
    {
        var wave = Math.Cos(i / 10.0) + Math.Sin(i / 19.0);
        var s = new Sample
        {
            Time=t, Cpu=28+wave*5+random.NextDouble()*10+(i%38==0?20:0),
            PCore=45+wave*8+random.NextDouble()*11, ECore=18+Math.Cos(i/5.0)*6+random.NextDouble()*8,
            CpuTemp=46+wave*2, CpuPower=59+random.NextDouble()*12, CpuMHz=5480+random.Next(120),
            CpuPowerStamp=t-200, CpuPowerWindowMs=1000, CpuPowerSource=CpuPowerPoint.Demo,
            CpuSource="Intel DTS · PawnIO", CpuClockSource="验证会话 · 模拟频率", CpuStamp=t-200, Dpc=.4+random.NextDouble()*.75,
            Gpu=49+Math.Cos(i/4.0)*5+Math.Sin(i/15.0)*8+random.NextDouble()*5,
            GpuTemp=52+Math.Sin(i/15.0)*1.5, GpuPower=122+random.NextDouble()*20, GpuPowerStamp=t-700,
            GpuPowerAgeMs=700, GpuMHz=2580, MemMHz=13500, VramUsed=6.2+wave*.55, VramTotal=12,
            VramTemp=62+wave*1.5, GpuSource="模拟显卡数据", NvEnc=0, NvDec=6+random.NextDouble()*3, Fan=35, FanRpm=1003,
            Memory=64.5+wave*3+random.NextDouble(), Commit=58.8+Math.Sin(i/42.0)*4+random.NextDouble()*.8,
            Total=32, Limit=47, Pool=832,
            FrameSource="前台提交", ForegroundFrames=true, Backend="内置模拟数据", Hz=240,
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
        FillPacing(s, i);
        var fp = new FastTelemetryPlane {CoreCount=28, P50Ms=(float)s.P50, P95Ms=(float)s.P95, Evidence=FrameEvidence.Valid};
#if STUDIO_DEMO
        s.CpuSource = "模拟封装温度";
        s.CpuClockSource = "模拟核心频率";
        s.CommitVelocity = 4 / 42d * Math.Cos(i / 42.0);
        fp.PhiStutter = (float)s.PhiStutter;
#endif
        for (int k=0;k<28;k++)
        {
            fp.CoreEfficiencyClass[k]=(byte)(k<16?1:0);
            fp.CoreLoads[k]=(float)(k<16 ? random.Next(18,92) : random.Next(2,45));
        }
        Bus.Plane1Fast.Publish(in fp);
        // Short, historical incident with a changing limit. The frozen
        // values must stay independent of the live readings below the graph.
        if(i is >=-192 and <=-133)
        {
            double fraction=i<=-149 ? (i+192d)/43 : (-133d-i)/16;
            fraction=Math.Clamp(fraction,0,1);
            s.Limit=i<-170?44:47;
            s.Memory+=(92.96875-s.Memory)*fraction;
            s.Commit+=((1-450/(47d*1024))*100-s.Commit)*fraction;
            s.Pool+=Math.Round(36*fraction);
            if(s.Commit>=95){s.Forecast=0;s.Severity=s.Commit>=97?3:2;}
        }
        s.Available=s.Total*(1-s.Memory/100);
        s.Committed=s.Limit*s.Commit/100;
        if(i==-149){s.Committed=47-450d/1024;s.Available=2.25;}
        long chargeTime=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        s.Charges=new ChargeView
        {
            Time=chargeTime, PeriodMs=60100, Groups=38, SessionMiB=16600, ResidentMiB=9800,
            Machine=new()
            {
                Time=chargeTime, Processes=219, TotalMiB=s.Committed*1024, PrivateMiB=21504,
                SessionZeroMiB=4904, ResidentMiB=12288, GapMiB=s.Committed*1024-21504, DriftMiB=1.25,
                PagedMiB=514, NonpagedMiB=s.Pool, SharedMiB=2746, PageTableMiB=96, PfnMiB=214, WslMiB=768
            },
            Care=new()
            {
                State="只记录建议", Detail="未调整后台进程的页面优先级。",
                Match=new()
                {
                    Time=chargeTime-180000, Live=false, MinAvailableGiB=2.25, MarginGiB=6, CommitPct=96.4,
                    LowSeconds=128, Actions=0, LeagueUiMiB=378, BrowserMiB=1280
                }
            },
            Rows=[
                new(){Name="simulation.exe", MiB=6815, ResidentMiB=2460, Count=1, Change=-126.4, Foreground=true},
                new(){Name="browser.exe", MiB=3640, ResidentMiB=3136, Count=18, Change=103.2},
                new(){Name="editor.exe", MiB=2272, ResidentMiB=1819, Count=3, Change=25.8},
                new(){Name="player.exe", MiB=1668, ResidentMiB=981, Count=6, Change=-3.2},
                new(){Name="worker.exe", MiB=604, ResidentMiB=430, Count=8, Change=583.6},
                new(){Name="sample.exe", MiB=512, ResidentMiB=364, Count=1, Change=256.1}
            ]
        };
        s.BaselineWindows=learned;
        s.CompetitionReason="前台帧间隔稳定，后台任务照常运行。";
        s.CompetitionState=paused?"off":"idle";
        if (i is >= -232 and <= -217 or >= -136 and <= -121)
        {
            s.CompetitionState="watching";
            s.OverlayProtected=false;
        }
        if (i is >= -84 and <= -40)
        {
            s.VideoActive=false; s.OverlayProtected=false; s.Scene="Daily"; s.MediaFps=s.MediaP99=double.NaN;
        }
        if (i is -211 or -210 or -58) s.AudioGlitch=true;
        s.ProcessScanStamp=t;s.Evidence=FrameEvidence.Valid;s.FrameSampleQpc=t;s.PresentPid=1000;
        RuleBook.Capture(s,t,false,t);
        lock (Gate) { Latest=s; Studio.Remember(s); Board.Push(s); TickCount++; TotalCpu+=8000; }
    }

#if STUDIO_DEMO
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(nint owner, string text, string caption, uint flags);

    // Do not hand arbitrary file content to ShellExecute. The controller emits
    // exactly a loopback origin and a one-time 32-byte hex launch fragment.
    static bool LaunchUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Port <= 0) return false;
        string prefix = $"http://127.0.0.1:{address.Port}/#";
        return url.Length == prefix.Length + 64 && url.StartsWith(prefix, StringComparison.Ordinal)
            && url.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789ABCDEF") < 0;
    }

    static int Main(string[] args)
    {
        const string sessionKey = "PULSE_STUDIO_DEMO_SESSION";
        bool interactive = args.Length == 0;
        if (args is ["--studio", var owner, "--test"])
        {
            if (!int.TryParse(owner, out int id) || id < 1 ||
                !Guid.TryParseExact(Environment.GetEnvironmentVariable(sessionKey), "N", out var session)) return 2;
            Root = Path.Combine(Data, $"session-{id}-{session:N}");
            return Directory.Exists(Path.Combine(Root, "test-data")) ? Studio.Serve(args) : 2;
        }
        if (!interactive && args is not ["--no-browser"]) return 2;

        string token = Guid.NewGuid().ToString("N");
        Root = Path.Combine(Data, $"session-{Environment.ProcessId}-{token}");
        string folder = Path.Combine(Root, "test-data");
        string marker = Path.Combine(folder, "test-url");
        string failure = "请把体验版解压到可写的本地文件夹，再双击打开。";
        try
        {
            if ((Directory.CreateDirectory(Data).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            Directory.CreateDirectory(folder);
            failure = "本地预览启动失败，请检查是否允许体验版运行子进程和访问本机回环地址。";
            start = DateTimeOffset.Now.AddSeconds(-5);
            Events = [new() {Time=start.AddHours(-5).ToUnixTimeMilliseconds(), Id=17, Record=1, Source="WHEA-Logger", Device="示例 PCIe 根端口"},
                      new() {Time=start.AddDays(-1).ToUnixTimeMilliseconds(), Id=4101, Record=2, Source="Display"}];
            if (Save(Config) != null) throw new InvalidOperationException();
            long at = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            for (int k = -1500; k <= 0; k++) Tick(k, at + k * 1000L);
            Environment.SetEnvironmentVariable(sessionKey, token, EnvironmentVariableTarget.Process);
            Studio.Open();
            long deadline = Environment.TickCount64 + 15000;
            string url = "";
            while (Studio.DemoRunning && Environment.TickCount64 < deadline)
            {
                try { if (File.Exists(marker)) url = File.ReadAllText(marker); } catch (IOException) { }
                if (LaunchUrl(url)) break;
                Thread.Sleep(40);
            }
            Environment.SetEnvironmentVariable(sessionKey, null, EnvironmentVariableTarget.Process);
            if (!LaunchUrl(url)) throw new InvalidOperationException();
            if (interactive)
            {
                failure = "无法打开默认浏览器，请在系统中设置默认浏览器后重试。";
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            failure = "预览已中断，请重新打开体验版。";
            // Let the production controller own its reload grace and timeout.
            // Every simulated run has the same historical incident to explore.
            for (int i = 1; Studio.DemoRunning; i++)
            {
                Thread.Sleep(1000);
                if (Studio.DemoRunning) Tick(i, DateTimeOffset.Now.ToUnixTimeMilliseconds());
            }
            return 0;
        }
        catch (Exception)
        {
            if (interactive) MessageBoxW(0, failure, "Pulse 模拟体验", 0x30);
            return 1;
        }
        finally
        {
            Ending = true;
            Studio.Close();
            // Never recursively remove data or enumerate other instances.
            try { Directory.Delete(folder); Directory.Delete(Root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
#else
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
#endif
}

#if STUDIO_DEMO
static partial class Studio
{
    internal static bool DemoRunning
    {
        get { lock (gate) return Volatile.Read(ref starting) != 0 || child != null; }
    }
}

// Never fall back to OS memory accounting if a sample has no machine totals.
sealed class CommitAccounts { internal MachineCharge Capture() => null; }
#endif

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
    internal static string Fallback(string memory=null)=>memory??"{\"samples\":0}";
}

static class Archive
{
    internal static string Replay(long stamp)
    {
        var times=new TelemetryBlackboard();
        long origin=stamp/10000*10000;
        for(int k=-60;k<=18;k++) times.Push(new Sample {Time=origin+k*10000L+5000,
            CpuTemp=52+3*Math.Sin(k/3.5)+Math.Cos(k*.91)+(k is -2 or -1?14:0),
            Cpu=32+8*Math.Sin(k/4.0), GpuTemp=58+2*Math.Cos(k/4.0), Dpc=k==-1?8.8:.4, Commit=68+k*.05});
        using var buffer=new MemoryStream();
        using(var w=new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("samples",times.Count); w.WriteNumber("stamp",stamp);
            w.WriteString("source","模拟"); w.WritePropertyName("series"); times.Write(w,false);
            w.WriteStartObject("offsetMs");
            foreach(var key in new[]{"cpu","cpuTemp","gpuTemp","dpc","commit"}){
                w.WriteStartArray(key);
                for(int k=-60;k<=18;k++)w.WriteNumberValue(key=="cpuTemp"?3100:8300);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}

// No network or installation code. State transitions only.
static class UpdateService
{
#if STUDIO_DEMO
    static readonly string version = typeof(App).Assembly.GetName().Version.ToString(3);
    internal static string Get() =>
        $$"""{"enabled":false,"canInstall":false,"current":"{{version}}","latest":"","state":"idle","progress":0,"message":"仅使用本地模拟数据。体验版不会检查或安装更新。","notes":"","url":""}""";
    internal static string Check() => Get();
    internal static string Cancel() => Get();
    internal static string Install(string expectedVersion) => Get();
#else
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
#endif
}

sealed class HudBladeFrame { }

sealed class PulseSnapshot { }
sealed class HudReport { }

static class ThermalPolicy { internal static bool ValidPackage(Sample s, long now)=>s.CpuStamp>0; }
static class LearningWindow { internal static bool HasTiming(Sample s)=>s.ComparableFrames; }
