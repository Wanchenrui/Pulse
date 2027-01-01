#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Pulse;

/// <summary>
/// Pulse 4 workload, protection and adaptive scheduling coordinator.
/// Zero constructor mutations. Called by the background sampler (plus 100 ms FastTick);
/// History() returns a synchronized immutable snapshot of the audit ring.
/// </summary>
internal sealed class BrainEngine : IDisposable
{
    private readonly ProcessBook book = new();
    internal ProcessBook Book => book;
    private readonly WorkloadClassifier classifier = new();
    private readonly ForegroundGuardian guardian = new();
    private readonly MemoryShield memory = new();
    private readonly CommitEpisode memoryEpisode = new();
    private readonly ThermalPolicy heat = new();
    private readonly BrainAudit audit;
    private readonly RuleBook rules;
    private readonly PowerCoordinator power;
    private readonly HybridJobScheduler jobs;
    private readonly Sample cached = new();
    private readonly HashSet<(int Pid, long Birth)> sessionExempt = new();
    private readonly string dataDir;

    private readonly List<(int Pid, long Birth)> deadHealed = new(16);
    private SeqLockBus? bus;
    private long pauseUntil, lastScan = -1;
    private HybridJobScheduler.Counts oldCounts;
    private bool priorGovernor;
    private int priorRate;
    private int priorGrade = -1, oldPid, oldLeases = -1;
    private bool priorLocked, priorFullscreen, priorDry = true, disposed, pressure, startupRecoveryDone;
    private string oldScene = "", detail = "", oldPolicy = "", oldPlan = "", oldReason = "", oldState = "", oldRule = "", oldMode = "";
    private ClosedLoopVerifier? thermalVerifier;
    private AuthorityState authority = AuthorityState.Observer;

    public bool Logging { get => audit.Logging; set => audit.Logging = value; }
    public bool FreshProcesses { get; set; }
    public static string? Validate(BrainConfig config) => RuleBook.Validate(config);
    public DecisionTrace[] History(DecisionTrace? sent = null) => audit.History(sent);

    /// <summary>Line-1 App.Main entrypoint for the 4-handle --job-keeper process.</summary>
    internal static int RunJobKeeper(string[] args) => JobGovernor.RunJobKeeper(args);

    /// <summary>Handoff verification (Contract §6 exit codes: 0, 32, 33, 34, 37).</summary>
    internal static int VerifyHeatHandoff(string dataDir) => PowerCoordinator.VerifyHeatHandoff(dataDir);

    /// <summary>Full release verification (Contract §6 exit codes: 0, 28, 32, 33, 34, 35, 37).</summary>
    internal static int VerifyReleased(string dataDir)
    {
        int heatCode = PowerCoordinator.VerifyHeatHandoff(dataDir);
        if (heatCode != 0) return heatCode;
        var held = new List<JobLease>();
        var leaseStore = new LeaseStore(dataDir);
        if (!leaseStore.Load(held))
            return leaseStore.SchemaUnknown ? 37 : 28;
        if (held.Count > 0) return 28;
        return new GovernorStore(dataDir).VerifyReleased();
    }

    public BrainEngine(string dataDir)
    {
        this.dataDir = dataDir;
        Directory.CreateDirectory(dataDir);
        audit = new BrainAudit(dataDir, buffered: true);
        jobs = new HybridJobScheduler(dataDir, audit);
        book.Learning = jobs.Learning;
        power = new PowerCoordinator(dataDir, new WindowsPowerSchemeAccess(), audit);
        rules = new RuleBook(audit);
        // Zero constructor mutations: all recovery happens lazily on the first authorized live tick.
    }

    internal void AttachBus(SeqLockBus b, string channel = "")
    {
        bus = b;
        book.Bus = b;
        book.Channel = channel;
        jobs.AttachBus(b);
    }

    public void Undo()
    {
        pauseUntil = Environment.TickCount64 + 1800000;
        if (startupRecoveryDone)
            jobs.Release("用户撤销并暂停 30 分钟");
        audit.Add("USER_PAUSE", "暂停后台让路", "30 分钟后恢复识别", !startupRecoveryDone, ["暂停不覆盖高温保护", "重新启用可提前结束暂停"]);
    }

    public void Resume()
    {
        pauseUntil = 0;
        audit.Add("USER_RESUME", "恢复后台让路", "重新检查场景与负载", false, ["仍受模拟开关、进程核验、豁免及隔离约束"]);
    }

    public void ReportStutter()
    {
        long now = Environment.TickCount64;
        pauseUntil = now + 1800000;
        try { jobs.Learning.Feedback(book, bus?.CurrentForegroundEpoch ?? 0, now, protect: false); }
        finally
        {
            if (startupRecoveryDone) jobs.Release("用户反馈卡顿，立即撤回并暂停让路 30 分钟");
        }
    }

    internal void RecordStutterContext(string[] evidence, FeedbackReplay? replay = null)
    {
        if (evidence.Length == 0) return;
        audit.Add("USER_CONTEXT", "卡顿时段回看", "反馈前的本机观测，原因待核对", false, evidence, replay: replay);
    }

    public void ProtectLastTarget(string? expectedTarget = null)
    {
        bool verified = jobs.Learning.Feedback(book, bus?.CurrentForegroundEpoch ?? 0,
            Environment.TickCount64, protect: true, expectedTarget);
        if (verified && startupRecoveryDone) jobs.Release("已按程序身份豁免近期目标");
    }

    public void ResetLearning()
    {
        if (!disposed) jobs.ResetLearning(Environment.TickCount64);
    }

    internal void Exempt(string exe, int pid, long birth)
    {
        if (pid > 0 && birth > 0 && book.All.TryGetValue(pid, out var row) && row.Birth == birth)
        {
            sessionExempt.Add((pid, birth));
            audit.Add("USER_EXEMPT", "会话豁免进程", row.Name, false, [$"PID {pid} 已验证创建时间"], row.Name, 1);
        }
        else if (exe.Length >= 5 && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            audit.Add("USER_EXEMPT_SKIP", "豁免验证未通过", exe, true, ["目标 PID 或创建时间不匹配，未添加豁免"], exe, 1);
        }
    }

    /// <summary>
    /// Pre-ETW fast spillover retraction hook for App.cs (P1-15): runs before EnableTraceEx2
    /// when ForegroundEpoch advances. Zero side effects if not Active or spillover inactive.
    /// </summary>
    internal void RetractSpilloverFast()
    {
        if (disposed || bus == null || authority != AuthorityState.Active || !jobs.SpilloverActive) return;
        ulong fgEpoch = 0;
        double pPct = 0, phi = 0;
        if (bus.Plane1Fast.TryRead(out var fast))
        {
            fgEpoch = fast.Header.ForegroundEpoch;
            pPct = fast.PCorePct;
            phi = fast.PhiStutter;
        }
        if (bus.Plane3Foreground.TryRead(out var fg) && fg.ForegroundEpoch > fgEpoch)
            fgEpoch = fg.ForegroundEpoch;
        jobs.FastRetractSpillover(pPct, phi, fgEpoch, heat.Stage, true, Environment.TickCount64);
    }

    /// <summary>
    /// 100 ms fast-plane hook triggered right after Bus.Plane1Fast.Publish.
    /// Enforces &lt;200 ms E-core spillover retraction and drains disjoint SPRT blocks.
    /// UiCommand ring is owned exclusively by App.DrainCommands(engine) so UI commands
    /// (TogglePin/CycleLayout/OpenStudio) are never swallowed here.
    /// </summary>
    internal void FastTick(BrainConfig config)
    {
        if (disposed || bus == null) return;
        long now = Environment.TickCount64;
        if (!bus.Plane1Fast.TryRead(out var fast)) return;
        ulong fgEpoch = fast.Header.ForegroundEpoch;
        if (bus.Plane3Foreground.TryRead(out var fg) && fg.ForegroundEpoch > fgEpoch)
            fgEpoch = fg.ForegroundEpoch;
        bool sameOwner = Timely(fast) && fast.Header.ForegroundEpoch == fgEpoch && fast.Header.ForegroundBirth > 0 &&
            fg.IdentityResolved != 0 && fg.Pid == fast.Header.ForegroundPid && fg.ProcessBirth == fast.Header.ForegroundBirth;
        bool trustworthy = sameOwner && fast.Evidence == FrameEvidence.Valid && fast.ForegroundFrames != 0 && fast.IsLoadingScreen == 0;
        if (fg.IdentityResolved != 0) book.ObserveForeground(fg.Pid, fg.ProcessBirth, now);
        if (authority == AuthorityState.Active && jobs.Count > 0 && memory.FastExit(config, fgEpoch, fg.Pid,
            fast.DominantSwapChain, fast.PresenterPid, trustworthy, fast.PhiStutter))
            jobs.Release("前台、帧状态或保护设置已变化，撤回内存调整");
        else if (authority == AuthorityState.Active && jobs.Count > 0 && jobs.FastConflict(fgEpoch, fg.Pid))
            jobs.Release("前台已切换，先撤回后台提示");
        else if (authority == AuthorityState.Active && jobs.Count > 0 && sameOwner)
            jobs.FastRegression(fast, now);
        if (jobs.Governor.Active && (!trustworthy || !config.JobGovernor || !config.AllowJobAssignment || !config.Learning || config.DryRun))
            jobs.Governor.ClearAndDisable("帧证据中断或限速已关闭");
        bool retracted = jobs.FastRetractSpillover(
            fast.PCorePct, fast.PhiStutter, fgEpoch, heat.Stage, config.Spillover && !config.DryRun && trustworthy, now);
        jobs.DrainSprtBlocks(heat.Stage);
        if (retracted) PublishBrainPlane(cached, now, fgEpoch, fast.Header.ForegroundPid, fast.Header.ForegroundBirth);
    }

    private static bool Timely(in FastTelemetryPlane fast)
    {
        long qpc = fast.Header.SampleQpc;
        return fast.Header.Generation > 0 && qpc > 0 && Stopwatch.GetElapsedTime(qpc).TotalMilliseconds is >= 0 and <= 600;
    }

    internal static bool SameFrameSource(Sample s, in FastTelemetryPlane fast) => !s.ForegroundFrames ||
        s.FrameEpoch != 0 && s.FrameEpoch == fast.Header.ForegroundEpoch && s.ForegroundPid == fast.Header.ForegroundPid &&
        s.FrameChain != 0 && s.FrameChain == fast.DominantSwapChain && s.PresentPid == fast.PresenterPid &&
        fast.ForegroundFrames != 0 && fast.Evidence == s.Evidence;

    private static unsafe void CopyFixed(string text, char* dst, int maxChars)
    {
        int n = Math.Min(text.Length, maxChars - 1);
        for (int i = 0; i < n; i++) dst[i] = text[i];
        dst[n] = '\0';
    }

    private static void CopyCounters(Sample source, Sample target)
    {
        target.TopCpu = source.TopCpu;
        target.TopCpuPct = source.TopCpuPct;
        target.WorkerCores = source.WorkerCores;
        target.Workers = source.Workers;
        target.WorkerMiB = source.WorkerMiB;
        target.GrowthTop = source.GrowthTop;
        target.Charges = source.Charges;
    }

    internal static int ProcessCadence(Sample s, double priorWorkers, bool leased, bool play, bool rules)
    {
        bool active = leased || WorkerBatches.AtFloor(priorWorkers) || s.Cpu >= 35 || s.PCore >= 55 ||
            s.CpuTemp >= 80 || s.Available < 4 || LearningWindow.IsStuttering(s) ||
            MemoryShield.Concern(s.Commit, s.Forecast) || rules;
        return active ? 850 : play || s.Cpu >= 18 ? 2800 : 5800;
    }

    private bool Processes(Sample s, long now, BrainConfig c)
    {
        bool changed = oldPid != s.ForegroundPid || s.Locked != priorLocked || s.Fullscreen != priorFullscreen;
        bool play = book.RunningGameId > 0 || oldScene is "Media" or "Competitive" or "HeavyGame";
        int cadence = ProcessCadence(s, cached.WorkerCores, jobs.Count > 0, play, c.Rules.Length > 0);
        bool scan = lastScan < 0 || changed || !book.Ready || FreshProcesses || now - lastScan >= cadence;
        if (scan)
        {
            if (book.Update(s, now, FreshProcesses)) CopyCounters(s, cached);
            lastScan = now;
        }
        else
        {
            book.RefreshActivity(s, now);
            CopyCounters(cached, s);
        }
        oldPid = s.ForegroundPid;
        priorLocked = s.Locked;
        priorFullscreen = s.Fullscreen;
        s.ProcessScanStamp = book.Ready && book.ForegroundKnown && s.ForegroundPid > 0 ? lastScan : 0;
        classifier.Update(s, book, now);
        return scan;
    }

    // A missing temperature affects only thermal writes. It does not turn
    // off a user-authorized processor policy with a healthy recovery record.
    internal static AuthorityState InitialAuthority(bool simulate, bool shadow, bool blocked, bool recovered) =>
        blocked ? AuthorityState.Blocked : simulate || shadow ? AuthorityState.Observer :
        recovered ? AuthorityState.Active : AuthorityState.Recovering;

    public void Tick(Sample s, BrainConfig config)
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        try
        {
            s.InvalidContext = false;
            jobs.Learning.Enabled = config.Learning;
            bool scan = Processes(s, now, config);
            bool shadow = book.LegacyRunning || book.CompetingPulse || !book.Ready;
            bool blocked = jobs.Blocked || power.Blocked;
            bool dry = config.DryRun || shadow || blocked;

            authority = InitialAuthority(config.DryRun, shadow, blocked, startupRecoveryDone);

            // Execute authorized startup crash recovery once on first live Active transition.
            if (authority == AuthorityState.Recovering)
            {
                jobs.RecoverStartupLeases();
                // Power ownership is recovered lazily by PowerCoordinator.Tick only with a valid
                // temperature source and permission. Missing or stale package readings cannot authorize a new power change.
                startupRecoveryDone = true;
                authority = AuthorityState.Active;
            }

            s.Authority = authority switch
            {
                AuthorityState.Active => nameof(AuthorityState.Active),
                AuthorityState.Blocked => nameof(AuthorityState.Blocked),
                AuthorityState.Releasing => nameof(AuthorityState.Releasing),
                AuthorityState.Recovering => nameof(AuthorityState.Recovering),
                AuthorityState.Candidate => nameof(AuthorityState.Candidate),
                _ => nameof(AuthorityState.Observer)
            };
            audit.Scene = s.Scene;
            if (oldScene != s.Scene || priorDry != dry)
            {
                oldScene = s.Scene;
                priorDry = dry;
                audit.Add("SCENE", "识别场景", s.SceneName, dry, [s.SceneReason,
                    blocked ? "恢复记录异常，锁定只读保护" :
                    shadow ? "旧版或竞争实例运行中，或进程快照缺失，限制为只读" :
                    dry ? "全局模拟，不发出调度或电源写入" : "自动执行仍需通过每项安全核验"]);
            }
            // The threshold and the ranking are independent. Losing a process
            // snapshot is not evidence that a memory incident has ended.
            bool rising = MemoryShield.Concern(s.Commit, s.Forecast) || s.GrowthTop.StartsWith("非分页池", StringComparison.Ordinal);
            var incident = memoryEpisode.Update(now, s.Commit, rising, s.Locked);
            pressure = memoryEpisode.Open;
            if (incident != CommitEvent.None)
            {
                string note = incident switch
                {
                    CommitEvent.Reached => "提交量已达 95%，请保存工作",
                    CommitEvent.Rising => "持续增长，核对进程占用",
                    CommitEvent.Interrupted => "提交量读数中断，暂时无法判断",
                    _ => "增长条件已解除，已连续复查 20 秒"
                };
                string context = s.GrowthTop.Length > 0 ? s.GrowthTop :
                    double.IsFinite(s.Commit) ? $"已提交 {s.Commit:0.0}%" : "缺少提交量读数";
                audit.Add("MEMORY_TREND", "内存增长观察", note, dry,
                    [context, "这里只记录观察结果，内存优先级调整另行核验。"]);
            }

            // Read fast/sensor bus snapshots when attached.
            ulong fgEpoch = 0, fgSwapChain = 0, diskGen = 0;
            int presenter = 0;
            long fgBirth = 0, diskQpc = 0;
            double avgDiskQueue = double.NaN;
            bool hasBusDisk = false;
            bool useBusDisk = bus != null;
            if (bus != null)
            {
                // A fresh bus head does not make the earlier copy used for policy fresh.
                // Delayed sensor/process reads must not extend the frame evidence window.
                s.FrameTimingExpired = s.ForegroundFrames && !FrameStamp.FreshAt(s, Stopwatch.GetTimestamp());
                if (bus.Plane1Fast.TryRead(out var fast))
                {
                    fgEpoch = fast.Header.ForegroundEpoch;
                    fgBirth = fast.Header.ForegroundBirth;
                    fgSwapChain = fast.DominantSwapChain;
                    presenter = fast.PresenterPid;
                }
                if (Timely(fast) && SameFrameSource(s, fast) &&
                    bus.Plane3Foreground.TryRead(out var fgPlane) && fgPlane.ForegroundEpoch == fgEpoch &&
                    fgEpoch != 0 && fgPlane.IdentityResolved != 0 && fgPlane.Pid == s.ForegroundPid &&
                    fgPlane.ProcessBirth == fgBirth && fgBirth > 0 && fast.Header.ForegroundPid == s.ForegroundPid &&
                    SceneClassifier.Foreground() == s.ForegroundPid && book.All.TryGetValue(s.ForegroundPid, out var current)
                    && current.Birth == fgBirth && bus.CurrentForegroundEpoch == fgEpoch)
                {
                    fgEpoch = fgPlane.ForegroundEpoch;
                    fgBirth = fgPlane.ProcessBirth;
                }
                else
                {
                    s.InvalidContext = true;
                    fgSwapChain = 0;
                }
                if (bus.Plane2Sensors.TryRead(out var sensorPlane) && sensorPlane.DiskSampleGeneration > 0)
                {
                    hasBusDisk = true;
                    diskGen = sensorPlane.DiskSampleGeneration;
                    diskQpc = sensorPlane.DiskSampleQpc;
                    avgDiskQueue = sensorPlane.AvgDiskQueue;
                }
            }
            if (fgBirth == 0 && book.All.TryGetValue(s.ForegroundPid, out var fgRow)) fgBirth = fgRow.Birth;
            s.Paused = now < pauseUntil;

            rules.Step(s, config, now, shadow || blocked);
            heat.Step(s, now, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rules.CoolRequested);
            bool wantOverlay = guardian.WantsWin10Overlay(classifier.Current, heat.Stage);
            bool executePower = config.Thermal && !config.DryRun && !blocked && heat.Fresh;
            power.Tick(heat, wantOverlay, now, executePower, useEvents: authority == AuthorityState.Active, holdForHandoff: shadow);
            s.ThermalGrade = heat.Grade;
            s.PCoreCapMHz = power.CurrentPCoreCapMHz;
            s.ECoreCapMHz = power.CurrentECoreCapMHz;

            bool previewHeat = dry || !config.Thermal || !heat.Fresh;
            if (priorGrade != heat.Grade || heat.Escalated)
            {
                priorGrade = heat.Grade;
                string grade = "G" + heat.Grade + " · " + ThermalPolicy.Label(heat.Grade);
                audit.Add("THERMAL_G" + heat.Grade, "分级控温判断", grade, previewHeat,
                    [heat.Reason, heat.Recovery, previewHeat ? "仅记录推荐档位" : power.Status], before: BrainAudit.Point(s));
                if (heat.Grade >= 2)
                    thermalVerifier = new ClosedLoopVerifier(now, s, fgBirth);
                else thermalVerifier = null;
            }
            if (thermalVerifier is { Done: false } verification)
            {
                if (verification.Check(now, s, fgBirth, out int at, out _, out var result))
                    audit.Add("THERMAL_T" + at, $"T+{at}s 温控复核", previewHeat ? "仅观测，未启用自动控温" : power.Status,
                        previewHeat, [result, "温度保护按持续低温条件释放，帧率变化不能强制开启睿频"],
                        before: verification.Before, after: BrainAudit.Point(s));
            }

            // L2 QoS Poisoning Healer (blocked during Pause)
            guardian.Tick(s, book, now, config.QosHealer, s.Paused || s.InvalidContext, dry, authority, config.Whitelist,
                sessionExempt, jobs.HealedInstances, jobs.Journal, jobs.ActiveLeases, audit);

            // L4: only a reversible, bounded page-priority lease. No forced eviction.
            memory.Prepare(s, book, now, config, dry, authority, useBusDisk, hasBusDisk ? diskGen : 0,
                hasBusDisk ? diskQpc : 0, avgDiskQueue, jobs, sessionExempt, audit,
                rules.YieldRequested || config.Thermal && heat.Fresh && heat.Grade > 0);

            // Prune exited processes from HealedInstances ledger only when holding live Active authority.
            if (authority == AuthorityState.Active && book.Ready && jobs.HealedInstances.Count > 0)
            {
                deadHealed.Clear();
                foreach (var h in jobs.HealedInstances)
                    if (!book.All.TryGetValue(h.Pid, out var hr) || hr.Birth != h.Birth)
                        deadHealed.Add(h);
                if (deadHealed.Count > 0)
                {
                    foreach (var h in deadHealed) jobs.HealedInstances.Remove(h);
                    jobs.Save();
                }
            }

            bool playing = s.GameForeground && !s.InvalidContext;
            string request = config.Thermal && heat.Fresh && heat.Grade >= 1 ? "降温优先，先检查后台计算" :
                config.Games && playing ? "游戏期间优先保障前台" :
                config.Media && s.MediaForeground && !s.GameForeground ? "前台正在播放，保护音视频进程" :
                config.Daily && !playing && !s.MediaForeground && s.Scene is "Daily" or "Compute" &&
                    (LearningWindow.IsStuttering(s) && s.PCore >= 55 || jobs.Live.Packing > 0) ? "复核桌面应用与后台计算竞争" :
                rules.YieldRequested ? "自定义让路条件已满足" : "";

            // L3 Scheduler (Utility Risk + Anti-Hijack + E-Core Packing IoPriority=1 + Spillover + JobGovernor + 47-block SPRT)
            jobs.Tick(s, book, now, config, request, dry, scan, s.Paused,
                config.Thermal && heat.Fresh ? heat.Stage : ThermalStage.Normal,
                fgEpoch, fgSwapChain, fgBirth, sessionExempt, rules.YieldRequested, presenter);

            memory.Finish(s, book, now, config, jobs, sessionExempt, audit);
            // Only a console gets named process aggregates. The machine-wide
            // counters are acquired separately, off this sampling thread.
            s.Charges = s.Locked ? null : s.Charges?.With(null, memory.Describe(now));
            s.HealedCount = guardian.HealedCount;
            var live = jobs.Live;
            s.Leases = live.Active;
            s.PackingCount = live.Packing;
            s.AntiHijackCount = live.Anti;
            s.ShieldedCount = live.Memory;
            s.PendingCount = live.Pending;
            s.GovernorActive = jobs.Governor.Active;
            s.Verifying = jobs.Sprt.Active;
            s.VerifiedBlocks = jobs.Sprt.Blocks;
            s.WaitingBaseline = jobs.Rechecking;
            s.BatchRisk = live.Packing > 0 ? jobs.ActiveRisk : jobs.MaxUtilityRisk;
            s.TrimmedCount = memory.TrimmedCount;
            s.SpilloverActive = jobs.SpilloverActive;
            s.GovernorRatePct = jobs.Governor.RatePct;
            s.SprtLambda = jobs.Sprt.LogLambda;
            jobs.Learning.Track(s, jobs.ActiveLeases, book, fgEpoch, fgBirth, now, !dry);
            jobs.Learning.Describe(s, now, dry, blocked || shadow, jobs.State);
            jobs.DescribeCompetition(s, now, blocked || shadow);

            Report(s, config, dry, shadow, blocked, request);
            // Mirror live status fields into cached so FastTick publishes a complete Plane4Brain snapshot.
            cached.BrainAlert = s.BrainAlert;
            cached.Paused = s.Paused;
            cached.BrainStatus = s.BrainStatus;
            cached.CommitVelocity = s.CommitVelocity;
            cached.Forecast = s.Forecast;
            cached.HealedCount = s.HealedCount;
            cached.AntiHijackCount = s.AntiHijackCount;
            cached.ShieldedCount = s.ShieldedCount;
            cached.TrimmedCount = s.TrimmedCount;
            cached.GovernorRatePct = s.GovernorRatePct;
            cached.PCoreCapMHz = s.PCoreCapMHz;
            cached.ECoreCapMHz = s.ECoreCapMHz;
            PublishBrainPlane(s, now, fgEpoch, s.ForegroundPid, fgBirth);
        }
        catch (Exception ex)
        {
            s.ProcessScanStamp = 0;
            s.GamePresent = true;
            jobs.Release("编排发生异常，撤销调度");
            s.Leases = jobs.Count;
            s.BrainStatus = "编排保护";
            HybridJobScheduler.Competition(s, "guarded", "调度已停止，正在核对恢复状态");
            s.BrainAlert = 2;
            s.BrainDetail = "停止调度并核验恢复 · " + ex.GetType().Name;
            if (oldState != s.BrainDetail)
            {
                oldState = s.BrainDetail;
                audit.Add("BRAIN_FAIL", "保护性停止", s.BrainDetail, true, ["不改变用户的电源选择"]);
            }
        }
    }

    private unsafe void PublishBrainPlane(Sample s, long now, ulong fgEpoch, int fgPid, long fgBirth)
    {
        if (bus == null) return;
        BrainTelemetryPlane plane = default;
        plane.Header.Generation = (ulong)now;
        plane.Header.ForegroundEpoch = fgEpoch;
        plane.Header.ForegroundPid = fgPid;
        plane.Header.ForegroundBirth = fgBirth;
        plane.Header.PublishQpc = Stopwatch.GetTimestamp();
        plane.Header.TopologyEpoch = OsCapabilities.Current.Topology.TopologyEpoch;
        plane.Authority = authority;
        plane.Workload = classifier.Current;
        plane.ThermalStage = heat.Stage;
        plane.AlertLevel = (byte)Math.Clamp(s.BrainAlert, 0, 255);
        plane.Paused = s.Paused ? (byte)1 : (byte)0;
        plane.SpilloverActive = jobs.SpilloverActive ? (byte)1 : (byte)0;
        plane.GovernorActive = jobs.Governor.Active ? (byte)1 : (byte)0;
        var current = jobs.Live;
        plane.ActiveLeases = current.Active;
        plane.PackingCount = current.Packing;
        plane.PendingCount = current.Pending;
        plane.Verifying = jobs.Sprt.Active ? (byte)1 : (byte)0;
        plane.WaitingBaseline = jobs.Rechecking ? (byte)1 : (byte)0;
        plane.VerifiedBlocks = jobs.Sprt.Blocks;
        plane.HealedCount = guardian.HealedCount;
        plane.AntiHijackCount = current.Anti;
        plane.ShieldedCount = current.Memory;
        plane.TrimmedCount = memory.TrimmedCount;
        plane.GovernorRatePct = jobs.Governor.RatePct;
        plane.PCoreCapMHz = power.CurrentPCoreCapMHz;
        plane.ECoreCapMHz = power.CurrentECoreCapMHz;
        plane.CommitVelocityPctPerSec = double.IsFinite(s.CommitVelocity) ? (float)s.CommitVelocity : float.NaN;
        plane.ForecastTo95Sec = (float)s.Forecast;
        plane.MaxUtilityRisk = (float)(current.Packing > 0 ? jobs.ActiveRisk : jobs.MaxUtilityRisk);
        plane.SprtLogLambda = (float)jobs.Sprt.LogLambda;
        JobLease? top = null;
        foreach (var l in jobs.ActiveLeases)
        {
            if (l.Releasing || l.PendingAcquisition || l.OwnedMask == JobChange.None) continue;
            top ??= l;
            if ((l.Kind & LeaseKind.Packing) != 0) { top = l; break; }
        }
        if (top != null)
        {
            plane.TopTargetPid = top.Pid;
            plane.TopTargetBirth = top.Birth;
            CopyFixed(top.Name, plane.TopTargetName, 48);
        }
        else if (s.TopCpu.Length > 0)
        {
            CopyFixed(s.TopCpu, plane.TopTargetName, 48);
        }
        CopyFixed(s.BrainStatus, plane.StatusShort, 32);
        bus.Plane4Brain.Publish(in plane);
    }

    private void Report(Sample s, BrainConfig config, bool dry, bool shadow, bool blocked, string request)
    {
        string mode = blocked ? "锁定" : shadow ? "只读" : dry ? "模拟" : "自动";
        if ((power.Warning && !shadow) || jobs.Warning || blocked) s.BrainAlert = 2;
        else if (rules.AlertRequested || pressure || audit.Failed || jobs.Learning.SaveFailed || jobs.Learning.Invalid || !book.Ready) s.BrainAlert = 1;
        else s.BrainAlert = 0;
        if (heat.Grade >= 2 && (s.CpuTemp >= 88 || s.Throttled || !heat.Fresh)) s.BrainAlert = Math.Max(s.BrainAlert, Math.Min(3, heat.Grade));
        if (jobs.Warning) s.BrainStatus = jobs.Pending ? "恢复待核验" : "调度保护";
        else if (shadow && !blocked) s.BrainStatus = book.Ready ? "交接中只读" : "等待读数";
        else if (power.Warning) s.BrainStatus = "请查电源";
        else if (rules.AlertRequested) s.BrainStatus = "规则提醒";
        else if (s.Paused) s.BrainStatus = "让路暂停";
        else if (jobs.Learning.Invalid) s.BrainStatus = "学习记录异常";
        else if (s.GovernorActive) s.BrainStatus = $"限速 {jobs.Governor.RatePct}%";
        else if (s.PackingCount > 0) s.BrainStatus = $"CPU 让路 {s.PackingCount}";
        else if (s.AntiHijackCount > 0) s.BrainStatus = $"反抢占 {s.AntiHijackCount}";
        else if (s.ShieldedCount > 0) s.BrainStatus = $"内存保护 {s.ShieldedCount}";
        else if (dry) s.BrainStatus = config.DryRun ? "模拟观察" : "只读保护";
        else if (heat.Grade >= 2 && config.Thermal) s.BrainStatus = !heat.Fresh ? "温控等待读数" :
            power.Status.Length > 0 ? power.Status : "温控保护";
        else if (request.Length > 0) s.BrainStatus = "让路待命";
        else s.BrainStatus = !config.Thermal ? "手动控温" : !heat.Fresh ? "温控只读" :
            power.Status.Length == 0 ? "自动观察" : power.Status;

        string policy = config.Thermal ? heat.Reason : "自动控温关闭，档位仅作参考";
        string rule = rules.Reason;
        string state = jobs.Warning ? "调度或恢复记录待核验" : jobs.State.Length > 0 ? jobs.State : request;
        if (oldCounts != jobs.Live || priorRate != s.GovernorRatePct || priorGovernor != s.GovernorActive || oldLeases != s.Leases || oldPolicy != policy || oldPlan != power.Status || oldState != state ||
            oldRule != rule || oldMode != mode || oldReason != s.BrainStatus)
        {
            oldCounts = jobs.Live; priorRate = s.GovernorRatePct; priorGovernor = s.GovernorActive;
            oldPolicy = policy; oldPlan = power.Status; oldLeases = s.Leases; oldMode = mode;
            oldState = state; oldRule = rule; oldReason = s.BrainStatus;
            detail = blocked ? "恢复记录不可核验，已锁定只读"
                : shadow ? book.LegacyRunning ? "旧版 PerformanceBar 正在运行，仅观察"
                    : book.CompetingPulse ? "检测到其他 Pulse 实例，仅观察" : "进程快照缺失，当前仅观察"
                : dry ? "模拟运行，未操作系统" : power.Status.Length > 0 ? power.Status : "自动调度可用";
            detail += " · G" + heat.Grade + " " + policy;
            if (state.Length > 0) detail += " · " + state;
            detail += $" · CPU 让路 {s.PackingCount} · 反抢占 {s.AntiHijackCount} · 内存 {s.ShieldedCount} · 待恢复 {s.PendingCount}";
            detail += s.GovernorActive ? $" · 限速 {s.GovernorRatePct}%" : " · 未限速";
            if (rule.Length > 0) detail += " · 规则 " + rule;
        }
        if (pressure && s.BrainAlert == 1 && !shadow && !blocked && !rules.AlertRequested && !jobs.Warning &&
            !power.Warning && !audit.Failed && !jobs.Learning.SaveFailed && !jobs.Learning.Invalid && book.Ready)
        {
            s.BrainStatus = s.Commit >= 95 ? "提交量已达 95%" : "内存复查中";
            s.BrainDetail = !double.IsFinite(s.Commit) ? "提交量读数中断，等待下一次采样。" :
                s.Commit >= 95 ? $"已提交 {s.Commit:0.0}%，请先保存工作。" :
                s.GrowthTop.StartsWith("非分页池", StringComparison.Ordinal) ? s.GrowthTop :
                MemoryShield.Concern(s.Commit,s.Forecast) ? MemoryShield.Describe(s.Commit,s.Forecast) :
                memoryEpisode.Reached ? "提交量回落到 94% 及以下且增长信号消失后，继续观察 20 秒。" :
                "增长信号消失，连续 20 秒没有再出现就结束复查。";
        }
        else s.BrainDetail = detail;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (startupRecoveryDone)
                jobs.Release("退出监控，恢复后台进程");
        }
        finally
        {
            try { jobs.Dispose(); power.Dispose(); }
            finally { book.Dispose(); audit.Dispose(); }
        }
    }
}
