using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace Pulse;

static unsafe partial class App
{
    public static string Root=>AppContext.BaseDirectory;
    public static string Data=Path.Combine(Root,"data");
    public static bool OwnSession,Testing,Soak,Offscreen,HudOnly;
    internal static DesktopLink Link;
    internal static readonly ManualResetEventSlim HudReady=new(false);
    public static bool ShouldHideOverlay(nint monitor)
    {
        var s=Latest;
        // Leave the display untouched while the new PID counters warm up.
        if(HudOnly&&TickCount<3&&!s.ActivityReady&&Uptime.ElapsedMilliseconds<4500)return true;
        return monitor!=0&&Array.IndexOf(s.ProtectedMonitors,monitor)>=0;
    }
    public static void ReportStutter()=>Command("stutter");
    public static void ProtectLastTarget(string expectedTarget=null)
    {
        if(Guid.TryParseExact(expectedTarget,"N",out var target)&&target!=Guid.Empty)
            Command("protect "+target.ToString("N"));
    }
    static readonly ConcurrentQueue<Action<Settings>> edits=new();
    static readonly ManualResetEventSlim settled=new(true);
    static int editing;
    public static string Channel=>Soak?".Soak":Testing?".Test":"";
    public static volatile bool Locked,Off,Ending;
    public static volatile Settings Config=new();
    public static volatile Sample Latest=new();
    public static readonly object Gate=new();
    public static readonly SeqLockBus Bus=new();
    public static readonly TelemetryBlackboard Board=new();
    public static HardwareEvent[] Events=[];
    public static readonly GameHistory LastGame=new();
    static BrainEngine brain;
    static readonly AutoResetEvent wake=new(false);
    static readonly ConcurrentQueue<(string Action,long At)> commands=new();
    public static readonly Stopwatch Uptime=Stopwatch.StartNew();
    public static long TickMs,TickCount,TotalCpu,TotalAlloc,PeakCpu;
    internal static readonly RecordingSpace Storage=new();
    internal static volatile string PeerWarning="";
    static volatile string localError="";
    static readonly RecorderSnapshot runtimeFile=new(),statusFile=new();
    static string PrimaryError=>localError.Length!=0?localError:PeerWarning;
    public static string ErrorText
    {
        get
        {
            string current=PrimaryError;
            if(current.Length!=0)return current;
            if(runtimeFile.Blocked)return "运行状态暂未更新，请检查 runtime.txt 是否被占用或缺少写入权限。正在重试。";
            if(statusFile.Blocked && Config.Logging && !Storage.Paused)
                return "传感器快照暂未更新，请检查 status.json 是否被占用或缺少写入权限。正在重试。";
            return "";
        }
        set=>localError=value??"";
    }
    static long logAfter;
    static DiskQueueHistory diskHistory;
    internal struct DiskQueueHistory
    {
        long lastQpc;
        float avg;
        internal float Read(Sample s,long nowQpc,bool active,out long stamp)
        {
            stamp=0;
            if(!active||!s.DiskCountersAvailable||s.DiskSampleQpc<=0||s.DiskSampleQpc>nowQpc||
                s.DiskSampleQpc<lastQpc||!double.IsFinite(s.Disk1Queue)||
                (s.DiskCount>=2&&!double.IsFinite(s.Disk2Queue)))return float.NaN;
            stamp=s.DiskSampleQpc;
            if(stamp==lastQpc)return avg;
            float raw=(float)(s.DiskCount>=2?Math.Max(s.Disk1Queue,s.Disk2Queue):s.Disk1Queue);
            avg=lastQpc==0||stamp-lastQpc>Stopwatch.Frequency*4?raw:avg*.7f+raw*.3f;
            lastQpc=stamp;
            return avg;
        }
    }

    public static void Error(string stage,Exception ex){
        ErrorText=stage+" · "+ex.GetType().Name+" "+ex.Message;
        if(Environment.TickCount64<logAfter)return;
        logAfter=Environment.TickCount64+5000;
        try{Append("errors.log",DateTime.Now.ToString("s")+" "+stage+" "+ex+"\n",1048576);}catch{}
    }
    public static void Append(string name,string text,long limit){
        var path=Path.Combine(Data,name);
        if(File.Exists(path)&&new FileInfo(path).Length>limit)File.Move(path,path+".1",true);
        File.AppendAllText(path,text,Encoding.UTF8);
    }
    static string Layout=>Path.Combine(Data,"layout.json");
    static readonly object settingsGate=new();
    internal static string Valid(Settings c)
    {
        string error=c.Validate();if(error!=null)return error;
        if(Testing && (!c.Brain.DryRun||c.Optics||c.Direct!=""||c.Proxy!=""))return "测试实例仅允许离线模拟";
        return null;
    }
    public static string Save(Settings c){
        lock(settingsGate){
            return SaveLocked(c);
        }
    }
    static string SaveLocked(Settings c){
        if(Config.Revision!=c.Revision)return "托盘或其他页面已修改配置，请重新载入";
        string error=Valid(c);if(error!=null)return error;
        if(c.Revision==int.MaxValue||c.Revision<0)return "设置版本无效";
        c.Revision++;
        try
        {
            byte[] data=JsonSerializer.SerializeToUtf8Bytes(c,Json.Default.Settings);
            if(data.Length>98304){c.Revision--;return "设置过长";}
            using(var file=new FileStream(Layout+".tmp",FileMode.Create,FileAccess.Write,FileShare.None))
            {file.Write(data);file.Flush(true);}
            if(File.Exists(Layout))File.Replace(Layout+".tmp",Layout,Layout+".bak",true);
            else File.Move(Layout+".tmp",Layout);
        }
        catch{c.Revision--;throw;}
        Config=c;
        if(HudOnly){Link?.ConfigChanged();Shell.Notify();}
        else wake.Set();
        return null;
    }
    // Menu callbacks and drag completion enqueue only small immutable intents.
    // A single writer serializes durable saves shared with the Studio revision check.
    public static void Edit(Action<Settings> edit)
    {
        edits.Enqueue(edit);settled.Reset();
        if(Interlocked.CompareExchange(ref editing,1,0)==0)ThreadPool.QueueUserWorkItem(static _=>RunEdits());
    }
    static void RunEdits()
    {
        do
        {
            while(edits.TryDequeue(out var first))
            {
                try
                {
                    lock(settingsGate)
                    {
                        var c=JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(Config,Json.Default.Settings),Json.Default.Settings);
                        first(c);
                        while(edits.TryDequeue(out var more))more(c);
                        var error=SaveLocked(c);if(error!=null)ErrorText=error;
                    }
                }
                catch(Exception ex){Error("保存设置",ex);}
            }
            Interlocked.Exchange(ref editing,0);
        }while(!edits.IsEmpty&&Interlocked.CompareExchange(ref editing,1,0)==0);
        if(Volatile.Read(ref editing)==0&&edits.IsEmpty)settled.Set();
    }
    internal static Settings ReadSettings(string layout,bool isolated)
    {
        foreach(var path in new[]{layout,layout+".bak"})
        {
            if(!File.Exists(path))continue;
            try
            {
                var c=JsonSerializer.Deserialize(File.ReadAllText(path),Json.Default.Settings);
                if(c==null||c.Validate()!=null)throw new InvalidDataException("布局无效");
                if(isolated||path!=layout){c.Brain.DryRun=true;c.Optics=false;c.Direct=c.Proxy="";}
                return c;
            }
            catch(Exception e){Error("读取配置",e);}
        }
        return null;
    }
    static void Load()
    {
        var settings=ReadSettings(Layout,Testing);
        if(settings!=null)Config=settings;
        if(Soak)Config.Lite=false;
        // A validated backup may outlive a missing primary. Recover its layout
        // in observe-only mode; leave the backup intact and keep the HUD read-only here.
        if(!HudOnly&&!File.Exists(Layout)&&(settings!=null||!File.Exists(Layout+".bak")))
        {
            var error=Save(Config);
            if(error!=null)ErrorText=error;
            wake.Reset();
        }
    }
    public static void Command(string cmd)
    {
        if(HudOnly){Link?.Action(cmd);return;}
        if(commands.Count<64)commands.Enqueue((cmd,Environment.TickCount64));
        wake.Set();
    }
    public static void Wake()
    {
        if(HudOnly){Link?.Report();return;}
        wake.Set();fastWake.Set();
    }
    public static DecisionTrace[] History(DecisionTrace sent=null)=>HudOnly?Link?.Audit??[]:brain?.History(sent)??[];

    static long lastWrite,lastSummary,nextStatus,nextTransition;
    static Sample lastPublished;
    internal static bool StateChanged(Sample prior,Sample s) => prior==null ||
        prior.VideoActive!=s.VideoActive || prior.OverlayProtected!=s.OverlayProtected || prior.LearnedWindows!=s.LearnedWindows || prior.NegativeFeedback!=s.NegativeFeedback || prior.FrameEpoch!=s.FrameEpoch || prior.ForegroundPid!=s.ForegroundPid || prior.GameForeground!=s.GameForeground ||
        prior.ForegroundFrames!=s.ForegroundFrames || prior.Scene!=s.Scene || prior.Authority!=s.Authority ||
        prior.ThermalGrade!=s.ThermalGrade || prior.PackingCount!=s.PackingCount || prior.ShieldedCount!=s.ShieldedCount ||
        prior.AntiHijackCount!=s.AntiHijackCount || prior.PendingCount!=s.PendingCount || prior.GovernorActive!=s.GovernorActive ||
        prior.SpilloverActive!=s.SpilloverActive || prior.Verifying!=s.Verifying || prior.Paused!=s.Paused;
    static int lastSeverity=-1;
    static string lastWarning="",previousFile="";
    static readonly StringBuilder csv=new(2048);
    static readonly string columns="Time,Scene,Alert,Source,"+string.Join(',',Catalog.All.Select(m=>m.Id))+",gameForeground,cpuStamp,gpuPowerStamp,gpuLoadStamp,gpuTempStamp,gpuDriverStamp,packingCount,antiHijackCount,shieldedCount,pendingCount,governorActive,governorRatePct,batchRisk,verifiedBlocks,videoActive,videoInFocus,overlayProtected,decodeProcesses,audioSessions,activityReady,learnedWindows,feedbackCount,baselineWindows,yieldWindows,efficiencyWindows,competitionState,competitionMs,competitionRequiredMs,limitGiB,forecastSpan,signalMask,headroomMiB,cpuPowerStamp,cpuPowerWindowMs,cpuPowerSource";

    internal static void AppendSampleMetrics(StringBuilder b,Sample s,Span<char> cell){
        bool current=s.HasCurrentFrames;
        b.Append(s.ForegroundFrames&&!current
            ? (s.InvalidContext||s.Evidence==FrameEvidence.ForegroundChanged?"前台身份未确认":"前台帧已过期") : s.FrameSource);
        foreach(var metric in Catalog.All){
            b.Append(',');
            if(metric.Frame&&!current)continue;
            double v=metric.Get(s);
            if(!double.IsFinite(v))continue;
            // Quantile ordering, small stutter/DPC values and the 95% commit
            // boundary matter when reading the same log back in Studio.
            string format=metric.Id=="commit"?"R":metric.Frame||metric.MediaFrame||
                metric.Id is "dpc" or "available" or "cpuPower"?"G9":"0.##";
            if(v.TryFormat(cell,out int n,format,System.Globalization.CultureInfo.InvariantCulture))b.Append(cell[..n]);
            else b.Append(v.ToString(format,System.Globalization.CultureInfo.InvariantCulture));
        }
    }
    internal static void Log(Sample s,long tick){
        bool changed=tick>=nextTransition && StateChanged(lastPublished,s);
        if(changed){lastPublished=s;nextTransition=tick+2000;}
        if(runtimeFile.Due(tick,nextStatus,changed||TickCount is 4 or 8 or 14)){
            nextStatus=tick+30000;
            var hud=Link?.ForLog(s.Time);
            timingReport.TryRead(out var timing);
            string path=Path.Combine(Data,"runtime.txt");
            nextStatus=runtimeFile.Publish(path,$"""
                PID={Environment.ProcessId}
                Version={UpdateService.Current}
                HudPID={Link?.HudPid??0}
                Elevated={daemonElevated}
                ForegroundRepairs={foreground?.Repairs??0}
                FastP99Ms={FastP99:0.0000}
                FastPeakMs={FastPeak:0.0000}
                {timing.Summary()}
                CoreReads={coreReads}
                CoreP99Ms={coreP99:F4}
                CorePeakMs={corePeak:F4}
                CoreAgeMs={coreAge}
                CorePeakAgeMs={corePeakAge}
                CoreAlloc={coreAlloc}
                FastTicks={FastTicks}
                FastAlloc={FastAlloc}
                FastSteadyB={FastSteadyAlloc}
                FastLate={FastLate}
                SensorReady={s.ActivityStamp>0}
                VideoActive={s.VideoActive}
                VideoInFocus={s.VideoInFocus}
                VideoEvidence={s.VideoEvidence}
                OverlayProtected={s.OverlayProtected}
                ProtectedScreens={s.ProtectedMonitors.Length}
                PresentPID={s.PresentPid}
                AppFPS={s.Fps:0.0}
                DesktopFPS={s.Desktop:0.0}
                DwmOwner={dwmOwner}
                DwmResult={dwmResult}
                DwmRetired={dwmFrames}
                DwmFrameIds={dwmIds}
                DwmRejected={dwmRejected}
                EventsLost={etwEventLoss}
                BuffersLost={etwBufferLoss}
                FrameEvidence={latestEvidence}
                PresentAgeMs={lastPresentAge:F1}
                FrameTicks={timingSamples}
                ValidFrameTicks={timingValid}
                DelayedFrameTicks={timingDelayed}
                MediaPID={s.MediaPresenterPid}
                MediaFPS={s.MediaFps:0.0}
                MediaP99={s.MediaP99:0.00}
                AudioSessions={s.AudioSessionCount}
                Decoders={s.DecodeProcessCount}
                AudioEvents={s.AudioEventsAvailable}
                AudioGlitches={s.AudioGlitches}
                Learning={s.LearningStage}
                LearnedWindows={s.LearnedWindows}
                BaselineWindows={s.BaselineWindows}
                YieldWindows={s.YieldWindows}
                EfficiencyWindows={s.EfficiencyWindows}
                Competition={s.CompetitionState}
                CompetitionMs={s.CompetitionMs}
                CompetitionRequiredMs={s.CompetitionRequiredMs}
                Feedback={s.NegativeFeedback}
                Time={DateTime.Now:O}
                Samples={TickCount}
                HudSameSample={hud!=null&&hud.ObservedSample==s.Time}
                HudSampleAgeMs={(hud!=null&&hud.ObservedSample>0?s.Time-hud.ObservedSample:-1)}
                Draws={hud?.Draws??0}
                {hud?.Status??"Visible=False"}
                CPU={s.CpuTemp}
                CPUStamp={s.CpuStamp}
                CPUSource={s.CpuSource}
                CPUPower={s.CpuPower:R}
                CPUPowerStamp={s.CpuPowerStamp}
                CPUPowerSource={s.CpuPowerSource}
                CPUPowerWindowMs={s.CpuPowerWindowMs}
                CPUEnergyDelta={s.CpuEnergyDelta}
                CPUEnergyExponent={s.CpuEnergyExponent}
                CPUPowerElapsedQpc={s.CpuPowerElapsed}
                CPUThermalStatus={(s.CpuStamp > 0 ? s.Throttled.ToString() : "Unknown")}
                GPU={s.GpuTemp}
                GpuPowerAgeMs={s.GpuPowerAgeMs}
                Disk1={s.Disk1Temp}
                Disk2={s.Disk2Temp}
                Hz={s.Hz}
                ETW={s.Backend}
                Level={s.Severity}
                SessionLocked={s.Locked}
                Scene={s.Scene}
                BrainState={s.BrainStatus}
                DryRun={Config.Brain.DryRun}
                Thermal={Config.Brain.Thermal}
                Games={Config.Brain.Games}
                Media={Config.Brain.Media}
                PowerStage={s.ThermalGrade}
                Leases={s.Leases}
                Packing={s.PackingCount}
                AntiHijack={s.AntiHijackCount}
                Shielded={s.ShieldedCount}
                GameMemory={Config.Brain.GameMemory}
                MemoryAudioKnown={s.AudioAttributionComplete}
                OwnHeap={IdleHeap.Status}
                Pending={s.PendingCount}
                RateLimited={s.GovernorActive}
                GovernorPct={s.GovernorRatePct}
                Spillover={s.SpilloverActive}
                Verifying={s.Verifying}
                VerifiedBlocks={s.VerifiedBlocks}
                Brain={s.BrainDetail}
                PhiStutter={s.PhiStutter:0.####}
                OsBuild={OsCapabilities.Current.BuildNumber}
                Gen2={GC.CollectionCount(2)}
                SampleCpu100ns={TotalCpu}
                SampleAlloc={TotalAlloc}
                DrawTime={hud?.DrawTicks??0}
                TimerFrequency={Stopwatch.Frequency}
                HistoryPaused={Storage.Paused}
                HistoryDiskFull={Storage.Failures}
                HistoryFreeMiB={Storage.FreeMiB}
                LastError={PrimaryError}

                """,tick);
        }
        if(!Config.Logging||Storage.Paused)return;
        if(tick>=lastWrite||s.Severity!=lastSeverity||s.Warning!=lastWarning){
            lastWrite=tick+(s.Severity>=2?3000:5000);
            var measuredAt=DateTimeOffset.FromUnixTimeMilliseconds(s.Time).LocalDateTime;
            string date=measuredAt.ToString("yyyyMMdd"),name="hardware-"+date+".csv";
            string target=Path.Combine(Data,name);
            var info=new FileInfo(target);
            if(info.Exists&&info.Length>16777216)File.Move(target,target+".1",true);
            if(previousFile!=target&&File.Exists(target)){
                string existing;
                using(var reader=new StreamReader(target))existing=reader.ReadLine();
                if(existing!=columns)File.Move(target,target+".schema-"+DateTime.Now.ToString("HHmmssfff"),false);
            }
            previousFile=target;
            var b=csv.Clear();
            if(!File.Exists(target))b.Append(columns).AppendLine();
            b.Append(measuredAt.ToString("O")).Append(',').Append(s.Scene).Append(',').Append(s.Severity).Append(',');
            Span<char> cell=stackalloc char[40];
            AppendSampleMetrics(b,s,cell);
            b.Append(s.GameForeground?",1":",0").Append(',').Append(s.CpuStamp).Append(',').Append(s.GpuPowerStamp)
                .Append(',').Append(s.GpuLoadStamp).Append(',').Append(s.GpuTempStamp).Append(',').Append(s.GpuDriverStamp)
                .Append(',').Append(s.PackingCount).Append(',').Append(s.AntiHijackCount).Append(',').Append(s.ShieldedCount)
                .Append(',').Append(s.PendingCount).Append(s.GovernorActive?",1":",0").Append(',').Append(s.GovernorRatePct)
                .Append(',').Append(s.BatchRisk.ToString("0.000",System.Globalization.CultureInfo.InvariantCulture)).Append(',').Append(s.VerifiedBlocks)
                .Append(s.VideoActive?",1":",0").Append(s.VideoInFocus?",1":",0").Append(s.OverlayProtected?",1":",0")
                .Append(',').Append(s.DecodeProcessCount).Append(',').Append(s.AudioSessionCount).Append(s.ActivityStamp>0?",1":",0")
                .Append(',').Append(s.LearnedWindows).Append(',').Append(s.NegativeFeedback)
                .Append(',').Append(s.BaselineWindows).Append(',').Append(s.YieldWindows).Append(',').Append(s.EfficiencyWindows)
                .Append(',').Append(s.CompetitionState).Append(',').Append(s.CompetitionMs).Append(',').Append(s.CompetitionRequiredMs)
                .Append(',');
            if(double.IsFinite(s.Limit)&&s.Limit.TryFormat(cell,out int size,"0.###",System.Globalization.CultureInfo.InvariantCulture))b.Append(cell[..size]);
            b.Append(',').Append(s.ForecastSpan).Append(',').Append(TelemetryBlackboard.Signal(s)).Append(',');
            double room=1024*TelemetryBlackboard.CommitRoom(s);
            if(double.IsFinite(room)&&room.TryFormat(cell,out int count,"0.########",System.Globalization.CultureInfo.InvariantCulture))b.Append(cell[..count]);
            var power=s.PowerPoint(s.Time);
            b.Append(',').Append(power.Stamp).Append(',').Append(power.WindowMs).Append(',').Append(power.Source);
            File.AppendAllText(target,b.AppendLine().ToString(),Encoding.UTF8);
            if(lastSeverity!=s.Severity||lastWarning!=s.Warning)Append("alerts.log",$"{DateTime.Now:s} L{s.Severity} {s.Warning} {s.Detail}\n",1048576);
            lastSeverity=s.Severity;lastWarning=s.Warning;
        }
        if(statusFile.Due(tick,lastSummary,changed||TickCount==4)){
            lastSummary=tick+30000;
            string path=Path.Combine(Data,"status.json");
            lastSummary=statusFile.Publish(path,JsonSerializer.Serialize(s,Json.Default.Sample),tick);
            if(Testing)Append("bench.csv",$"{DateTime.Now:O},{TickCount},{TotalCpu},{PeakCpu},{TotalAlloc},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{Environment.WorkingSet},{Link?.Hud.Draws??0},{Link?.Hud.DrawTicks??0},{Link?.Hud.LastDraw??0}\n",1048576);
        }
    }

    // Zero-alloc 100 ms per-core load reader for FastTelemetryPlane (Plane 1).
    sealed class FastCoreSampler
    {
        [StructLayout(LayoutKind.Sequential)]
        struct ProcTimes { public long Idle, Kernel, User, Dpc, Interrupt; public uint Interrupts; }
        [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int info, ProcTimes* buf, int size, out int used);
        readonly ProcTimes[] prev = new ProcTimes[64];
        readonly float[] lastLoads = new float[64];
        float lastCpu = float.NaN, lastDpc = float.NaN, lastP = float.NaN, lastE = float.NaN;
        int prevCount, lastValidCount;
        bool hasValid;

        public bool SampleInto(ref FastTelemetryPlane plane)
        {
            var caps = OsCapabilities.Current;
            var topo = caps.Topology;
            fixed (byte* effPtr = plane.CoreEfficiencyClass, parkPtr = plane.CoreParked)
            {
                caps.ReadLiveCoreStates(new Span<byte>(effPtr, 64), new Span<byte>(parkPtr, 64), out int lpCount);
                plane.CoreCount = lpCount;
            }
            plane.CpuPct = lastCpu;
            plane.DpcPct = lastDpc;
            plane.PCorePct = lastP;
            plane.ECorePct = lastE;
            ProcTimes* cur = stackalloc ProcTimes[64];
            if (NtQuerySystemInformation(8, cur, 64 * sizeof(ProcTimes), out int n) != 0 || n <= 0 || n > 64 * sizeof(ProcTimes) || n % sizeof(ProcTimes) != 0)
            {
                prevCount = 0;
                return false;
            }
            int count = n / sizeof(ProcTimes);
            if (prevCount == count)
            {
                long checkDt = 0;
                for (int i = 0; i < count; i++) checkDt += cur[i].Kernel - prev[i].Kernel + cur[i].User - prev[i].User;
                if (checkDt == 0 && hasValid && lastValidCount == count)
                {
                    // Short wake (<15.6 ms timer tick): reuse last valid sample without flashing zeros or NaN.
                    plane.CoreCount = count;
                    for (int i = 0; i < count; i++) plane.CoreLoads[i] = lastLoads[i];
                    return false;
                }
            }
            bool valid = prevCount == count;
            long dtAll = 0, idleAll = 0, dpcAll = 0, pTot = 0, pBusy = 0, eTot = 0, eBusy = 0;
            byte minEff = topo.MinEfficiencyClass, maxEff = topo.MaxEfficiencyClass;
            for (int i = 0; i < count; i++)
            {
                long dt = cur[i].Kernel - prev[i].Kernel + cur[i].User - prev[i].User;
                long di = cur[i].Idle - prev[i].Idle;
                long dd = cur[i].Dpc - prev[i].Dpc;
                prev[i] = cur[i];
                if (dt <= 0 || di < 0 || dd < 0)
                {
                    valid = false;
                    plane.CoreLoads[i] = hasValid ? lastLoads[i] : 0;
                    continue;
                }
                float load = (float)Math.Clamp(100.0 * (dt - di) / dt, 0, 100);
                plane.CoreLoads[i] = valid ? load : (hasValid ? lastLoads[i] : 0);
                dtAll += dt; idleAll += di; dpcAll += dd;
                byte eff = plane.CoreEfficiencyClass[i];
                if (topo.HasHeterogeneousCores)
                {
                    if (eff == maxEff) { pTot += dt; pBusy += Math.Max(0, dt - di); }
                    else if (eff == minEff) { eTot += dt; eBusy += Math.Max(0, dt - di); }
                }
            }
            prevCount = count;
            plane.CoreCount = count;
            if (valid && dtAll > 0)
            {
                lastCpu = plane.CpuPct = (float)Math.Clamp(100.0 * (dtAll - idleAll) / dtAll, 0, 100);
                lastDpc = plane.DpcPct = (float)Math.Clamp(100.0 * dpcAll / dtAll, 0, 100);
                lastP = plane.PCorePct = pTot > 0 ? (float)Math.Clamp(100.0 * pBusy / pTot, 0, 100) : float.NaN;
                lastE = plane.ECorePct = eTot > 0 ? (float)Math.Clamp(100.0 * eBusy / eTot, 0, 100) : float.NaN;
                for (int i = 0; i < count; i++) lastLoads[i] = plane.CoreLoads[i];
                lastValidCount = count;
                hasValid = true;
                return true;
            }
            return false;
        }
    }

    static string ReadFixedExe(ref UiCommand cmd)
    {
        fixed (char* p = cmd.TargetExe)
        {
            int len = 0;
            while (len < 64 && p[len] != '\0') len++;
            return len == 0 ? "" : new string(p, 0, len);
        }
    }

    static readonly StutterHistory recentActivity=new();
    static void DrainCommands(BrainEngine engine)
    {
        while (commands.TryDequeue(out var request))
        {
            var (action,at)=request;
            if (action == "undo") engine.Undo();
            else if (action == "resume") engine.Resume();
            else if (action == "stutter")
            {
                engine.ReportStutter();
                // Never hold up the rollback for formatting or diagnostic I/O.
                if(!Locked&&!Off)
                {
                    // Anchor the replay to receipt, never to the end of a slow rollback.
                    var evidence=recentActivity.Describe(at);
                    if(evidence.Length!=0)engine.RecordStutterContext(evidence,recentActivity.Clip(at));
                }
            }
            else if (action == "resetlearn") engine.ResetLearning();
            else if (action.StartsWith("protect ",StringComparison.Ordinal)) engine.ProtectLastTarget(action[8..]);
        }
        while (Bus.TryDequeueCommand(out var cmd))
        {
            switch (cmd.Kind)
            {
                case UiCommandKind.UndoPauseYield:
                    engine.Undo();
                    break;
                case UiCommandKind.ResumeYield:
                    engine.Resume();
                    break;
                case UiCommandKind.ExemptProcess:
                    string exe = ReadFixedExe(ref cmd);
                    if (exe.Length > 0 && cmd.TargetPid > 0 && cmd.TargetBirth > 0 &&
                        Native.QueryProcessIdentity(cmd.TargetPid, out long liveBirth, out string liveExe) &&
                        liveBirth == cmd.TargetBirth &&
                        string.Equals(liveExe, exe, StringComparison.OrdinalIgnoreCase))
                    {
                        engine.Exempt(liveExe, cmd.TargetPid, cmd.TargetBirth);
                    }
                    break;
            }
        }
    }
    internal static bool ClientCommand(in UiCommand request)
    {
        var cmd=request;
        switch(cmd.Kind)
        {
            case UiCommandKind.TogglePin:Edit(c=>c.Horizon.Pinned=!c.Horizon.Pinned);return true;
            case UiCommandKind.CycleLayout:
                Edit(c=>{int cur=c.Choose(Latest);c.Auto=false;
                    c.Page=cmd.Argument is >=100 and <=102?cmd.Argument-100:(cur+(cmd.Argument<0?2:1))%3;});
                return true;
            case UiCommandKind.OpenStudio:Studio.Open();return true;
            case UiCommandKind.ExemptProcess:
                var name=ReadFixedExe(ref cmd);
                if(name.Length==0||cmd.TargetPid<=0||cmd.TargetBirth<=0||
                   !Native.QueryProcessIdentity(cmd.TargetPid,out var birth,out string exe)||
                   birth!=cmd.TargetBirth||!name.Equals(exe,StringComparison.OrdinalIgnoreCase))return true;
                Edit(c=>{var list=c.Brain.Whitelist??[];
                    if(!list.Contains(exe,StringComparer.OrdinalIgnoreCase))c.Brain.Whitelist=[..list,exe];});
                return false;
            default:return false;
        }
    }

    static void PublishSensorsPlane(Sample s, ulong fgEpoch, int fgPid, long fgBirth, long nowQpc, bool newDiskSample)
    {
        float avgQ=diskHistory.Read(s,nowQpc,newDiskSample,out long diskStamp);
        bool hasDisk=diskStamp>0;
        var p = new SensorTelemetryPlane
        {
            Header = new PlaneHeader
            {
                Generation = (ulong)TickCount,
                ForegroundEpoch = fgEpoch,
                ForegroundPid = fgPid,
                ForegroundBirth = fgBirth,
                SampleQpc = nowQpc,
                PublishQpc = Stopwatch.GetTimestamp(),
                TopologyEpoch = OsCapabilities.Current.Topology.TopologyEpoch,
                ValidMask = (s.CpuStamp > 0 ? 1u : 0u) | (double.IsFinite(s.GpuTemp) ? 2u : 0u) | (double.IsFinite(s.Available) ? 4u : 0u) | (hasDisk ? 8u : 0u)
            },
            CpuStamp = s.CpuStamp,
            DiskSampleQpc = diskStamp,
            DiskSampleGeneration = (ulong)diskStamp,
            CpuTemp = (float)s.CpuTemp,
            CpuPower = (float)s.CpuPower,
            GpuLoad = (float)s.Gpu,
            GpuTemp = (float)s.GpuTemp,
            GpuPower = (float)s.GpuPower,
            GpuMHz = (float)s.GpuMHz,
            MemMHz = (float)s.MemMHz,
            VramUsedGiB = (float)s.VramUsed,
            VramTotalGiB = (float)s.VramTotal,
            VramTemp = (float)s.VramTemp,
            NvEnc = (float)s.NvEnc,
            NvDec = (float)s.NvDec,
            MemoryPct = (float)s.Memory,
            AvailableGiB = (float)s.Available,
            TotalGiB = (float)s.Total,
            CommitPct = (float)s.Commit,
            CommittedGiB = (float)s.Committed,
            CommitLimitGiB = (float)s.Limit,
            PoolMiB = (float)s.Pool,
            Disk1Temp = (float)s.Disk1Temp,
            Disk2Temp = (float)s.Disk2Temp,
            Disk1ReadMiB = (float)s.Disk1Read,
            Disk1WriteMiB = (float)s.Disk1Write,
            Disk2ReadMiB = (float)s.Disk2Read,
            Disk2WriteMiB = (float)s.Disk2Write,
            Disk1Ms = (float)s.Disk1Ms,
            Disk2Ms = (float)s.Disk2Ms,
            Disk1Ops = (float)s.Disk1Ops,
            Disk2Ops = (float)s.Disk2Ops,
            Disk1Queue = (float)s.Disk1Queue,
            Disk2Queue = (float)s.Disk2Queue,
            AvgDiskQueue = avgQ,
            DownKiB = (float)s.Down,
            UpKiB = (float)s.Up,
            PingMs = (float)s.Ping,
            ProxyPingMs = (float)s.ProxyPing,
            VolumePct = (float)s.Volume,
            AudioPeakPct = (float)s.AudioPeak,
            BatteryPct = (float)s.Battery,
            Throttled = s.Throttled ? (byte)1 : (byte)0,
            GpuThrottled = s.GpuThrottled ? (byte)1 : (byte)0,
            Remote = s.Remote ? (byte)1 : (byte)0,
            Locked = s.Locked ? (byte)1 : (byte)0
        };
        Bus.Plane2Sensors.Publish(in p);
    }

    static void CopyFastToSample(in FastTelemetryPlane f,Sample s)
    {
        s.Fps=f.ForegroundFrames!=0?f.Fps:double.NaN;s.Desktop=f.DesktopFps;
        s.ForegroundFrames=f.ForegroundFrames!=0;s.FrameCount=f.FrameCount;s.Evidence=f.Evidence;
        s.MediaPresenterPid=f.MediaPresenterPid;s.MediaFps=f.MediaFps;s.MediaP99=f.MediaP99;s.MediaChain=f.MediaChain;
        s.FrameEpoch=f.Header.ForegroundEpoch;s.FrameChain=f.DominantSwapChain;s.PresentPid=f.PresenterPid;
        s.FrameSampleQpc=f.Header.SampleQpc;s.FramePublishQpc=f.Header.PublishQpc;
        s.Spikes=f.Spikes;s.Low=f.Low1Pct;s.P50=f.P50Ms;s.P95=f.P95Ms;s.P99=f.P99Ms;
        s.PhiStutter=f.PhiStutter;s.IsLoadingScreen=f.IsLoadingScreen!=0;
        for(int i=0;i<7;i++)s.Bins[i]=f.Bins[i];
        s.FrameSource=s.ForegroundFrames?"前台提交":double.IsFinite(s.Desktop)?"桌面合成":"等待帧";
        s.Backend=frameState;s.Hz=f.Hz;
    }

    [DllImport("kernel32.dll")]static extern bool GetThreadTimes(nint thread,out long c,out long e,out long k,out long u);
    static long Cpu(){GetThreadTimes(-2,out _,out _,out var k,out var u);return k+u;}

    static int VerifyReleased()=>BrainEngine.VerifyReleased(Data);
    static int VerifyHeatHandoff()=>BrainEngine.VerifyHeatHandoff(Data);
}
