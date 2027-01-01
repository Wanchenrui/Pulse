#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Pulse;

/// <summary>
/// 2-state variable-dt Joseph-form Kalman filter over [Commit%, dCommit/dt (%/s)]
/// paired with standardized-innovation CUSUM (h = 5.0) to de-duplicate alert episodes.
/// </summary>
internal sealed class CommitKalman
{
    private double commit, velocity;
    private double p00 = 1.0, p01 = 0.0, p11 = 0.5;
    private double lastLimit = double.NaN;
    private long lastMs = -1;
    private bool initialized;
    private int rising;
    private double previous;

    internal double CommitEstimate => initialized ? commit : double.NaN;
    internal double VelocityPctPerSec => initialized ? velocity : double.NaN;
    internal double Cusum { get; private set; }
    internal bool AlertActive { get; private set; }
    internal bool AlertJustOpened { get; private set; }
    internal double ForecastTo95Sec
    {
        get
        {
            if (!initialized) return double.NaN;
            if (commit >= 95.0) return 0.0;
            if (rising < 4 || velocity <= 0.001) return double.NaN;
            return Math.Min(86400.0, (95.0 - commit) / velocity);
        }
    }

    internal void Reset(double commitPct, double limitGiB, long nowMs)
    {
        previous = commit = commitPct;
        rising = 0;
        AlertJustOpened = false;
        velocity = 0.0;
        p00 = 1.0;
        p01 = 0.0;
        p11 = 0.5;
        lastLimit = limitGiB;
        lastMs = nowMs;
        Cusum = 0.0;
        AlertActive = false;
        initialized = double.IsFinite(commitPct);
    }

    internal void Update(double commitPct, double limitGiB, long nowMs)
    {
        AlertJustOpened = false;
        if (!double.IsFinite(commitPct)) { Reset(double.NaN, limitGiB, nowMs); return; }
        rising = commitPct > previous + 0.005 ? Math.Min(1000, rising + 1) : 0;
        previous = commitPct;

        // Reset velocity covariance on CommitLimit jumps (pagefile growth) or suspend gaps.
        bool limitJumped = double.IsFinite(lastLimit) && double.IsFinite(limitGiB)
            && Math.Abs(limitGiB - lastLimit) / Math.Max(1.0, lastLimit) > 0.02;
        if (!initialized || limitJumped || nowMs <= lastMs || nowMs - lastMs > 10000)
        {
            Reset(commitPct, limitGiB, nowMs);
            return;
        }

        double dt = Math.Clamp((nowMs - lastMs) / 1000.0, 0.05, 10.0);
        lastMs = nowMs;
        if (double.IsFinite(limitGiB)) lastLimit = limitGiB;

        const double q = 0.02; // process acceleration spectral density
        const double r = 0.25; // measurement variance (%^2)

        // Predict: x^- = F x, P^- = F P F^T + Q
        double cPred = commit + dt * velocity;
        double vPred = velocity;
        double fp00 = p00 + dt * p01;
        double fp01 = p01 + dt * p11;
        double fp10 = p01;
        double fp11 = p11;
        double p00m = fp00 + dt * fp01 + q * (dt * dt * dt / 3.0);
        double p01m = fp01 + q * (dt * dt / 2.0);
        double p11m = fp11 + q * dt;
        double p10m = p01m;

        // Innovation
        double nu = commitPct - cPred;
        double s = Math.Max(1e-6, p00m + r);
        double k0 = p00m / s;
        double k1 = p10m / s;

        commit = Math.Clamp(cPred + k0 * nu, 0.0, 100.0);
        velocity = vPred + k1 * nu;

        // Joseph-form covariance update: P = (I - K H) P^- (I - K H)^T + K R K^T
        double a00 = 1.0 - k0;
        double a10 = -k1;
        // M = (I - K H) * P^-
        double m00 = a00 * p00m;
        double m01 = a00 * p01m;
        double m10 = a10 * p00m + p10m;
        double m11 = a10 * p01m + p11m;
        // P = M * (I - K H)^T + K * R * K^T
        p00 = Math.Max(1e-6, m00 * a00 + k0 * r * k0);
        double newP01 = m00 * a10 + m01 + k0 * r * k1;
        p11 = Math.Max(1e-6, m10 * a10 + m11 + k1 * r * k1);
        p01 = newP01;

        // Standardized-innovation CUSUM (k = 0.5, h = 5.0)
        double z = nu / Math.Sqrt(s);
        Cusum = Math.Max(0.0, Cusum + z - 0.5);
        if (!AlertActive && Cusum >= 5.0)
        {
            AlertActive = true;
            AlertJustOpened = true;
        }
        else if (AlertActive && Cusum < 1.0)
        {
            AlertActive = false;
        }
    }
}

/// <summary>
/// Reversible cold-page hint. No trim, heap purge or forced eviction. Admission requires
/// persistent physical pressure, stable attribution, quiet storage and no interactive playback.
/// Only one target is held at a time. Re-evaluate safety, pressure and frame health throughout each trial.
/// </summary>
internal sealed class MemoryShield
{
    private const long MinWorkingSetBytes = 384L * 1024 * 1024;
    private const long ColdRequiredMs = 180_000;
    internal const long DesktopHoldMs = 60_000;
    private bool pressureWasGame;
    internal readonly CommitKalman Kalman = new();
    private long nextAcquire;

    private ulong lastConsumedDiskGen;
    private long lastDiskQpc;
    private int quietDiskStreak;
    internal int TrimmedCount => 0; // v3 telemetry compatibility.
    internal int QuietDiskStreak => quietDiskStreak;

    private long pressureSince = -1, reliefSince = -1, lastPressure = -1;
    private bool pressureHeld, trendLogged;
    internal static bool Concern(double commit, double forecast) =>
        commit >= 95 || (commit >= 80 && forecast is > 0 and < 180);
    internal static string Describe(double commit, double forecast) => commit >= 95
        ? $"提交量已达 {commit:0.0}%"
        : $"提交量 {commit:0.0}%，按当前趋势约 {forecast:0} 秒后可能达到 95%";

    // Only real physical pressure permits changing page priority. Predictions are advisory.
    internal bool Pressure(double free, double commit, long now, double margin = 0)
    {
        bool playing = margin > 0;
        if (playing != pressureWasGame || !double.IsFinite(free) || free < 0 || now < lastPressure || now - lastPressure > 5000)
        {
            pressureSince = reliefSince = -1;
            pressureHeld = false;
        }
        pressureWasGame = playing;
        lastPressure = now;
        if (!double.IsFinite(free) || free < 0) return false;
        if (playing ? free < margin : free < 4 || (free < 6 && commit >= 90))
        {
            reliefSince = -1;
            if (pressureSince < 0) pressureSince = now;
            if (now - pressureSince >= 5000) pressureHeld = true;
        }
        else
        {
            pressureSince = -1;
            if (playing ? free >= margin + .75 : free >= 6 || (free >= 5 && commit < 85))
            {
                if (reliefSince < 0) reliefSince = now;
                if (now - reliefSince >= 15000) pressureHeld = false;
            }
            else reliefSince = -1;
        }
        return pressureHeld;
    }

    internal static bool Cold(bool valid, double cores, long coldSince, long now, long workingSet) =>
        valid && cores is >= 0 and < .02 && coldSince >= 0 && now - coldSince >= ColdRequiredMs
        && workingSet >= MinWorkingSetBytes;

    internal bool ObserveDiskSample(
        ulong gen, long sampleQpc, long nowQpc, long qpcFreq,
        double avgDiskQueue, double disk1Ops, double disk1Ms, double disk2Ops, double disk2Ms)
    {
        if (sampleQpc <= 0 || qpcFreq <= 0)
        {
            quietDiskStreak = 0;
            return false;
        }
        if (gen == 0 || sampleQpc > nowQpc || (nowQpc - sampleQpc) * 1000d / qpcFreq > 2500
            || gen < lastConsumedDiskGen)
        {
            quietDiskStreak = 0;
            return false;
        }
        if (gen == lastConsumedDiskGen) return quietDiskStreak >= 3;

        double ageMs = (nowQpc - sampleQpc) * 1000.0 / qpcFreq;
        double gapMs = lastDiskQpc > 0 ? (sampleQpc - lastDiskQpc) * 1000.0 / qpcFreq : 1000.0;
        lastConsumedDiskGen = gen;
        lastDiskQpc = sampleQpc;

        bool fresh = ageMs is >= 0 and <= 2500.0 && gapMs is >= 0 and <= 3500.0;
        bool queueOk = double.IsFinite(avgDiskQueue) && avgDiskQueue is >= 0 and < 0.3;
        bool hasAnyDisk = double.IsFinite(disk1Ops) || double.IsFinite(disk2Ops);
        bool d1Ok = !double.IsFinite(disk1Ops) || disk1Ops == 0 || (double.IsFinite(disk1Ms) && disk1Ms is >= 0 and < 8.0 && disk1Ops > 0);
        bool d2Ok = !double.IsFinite(disk2Ops) || disk2Ops == 0 || (double.IsFinite(disk2Ms) && disk2Ms is >= 0 and < 8.0 && disk2Ops > 0);

        if (fresh && queueOk && hasAnyDisk && d1Ok && d2Ok)
            quietDiskStreak = Math.Min(3, quietDiskStreak + 1);
        else
            quietDiskStreak = 0;
        return quietDiskStreak >= 3;
    }

    internal static bool SafeContext(Sample s, long now) => s.ActivityFresh(now) && !s.Locked && !s.InvalidContext &&
        !s.GamePresent && !s.GameForeground && !s.MediaPlayback && !s.MediaForeground && s.Scene != "Media" &&
        !s.IsLoadingScreen && !s.AudioGlitch && !s.HardwareNoise && !s.Remote && s.PhiStutter == 0 &&
        s.AudioPids.Length == 0 && s.DecodePids.Length == 0 && s.EncodePids.Length == 0 &&
        !(s.NvEnc >= 1 || s.NvDec >= 1 || s.AudioPeak >= .20);
    private string? releaseReason;
    internal static bool Hold(bool safe, bool pressure, long age, bool game) =>
        safe && pressure && age >= 0 && age < (game ? GameHoldMs : DesktopHoldMs);

    private readonly GameMemory game = new();
    private readonly MatchMemory match = new();
    private bool inGame, mayStart, wasGame;
    private long lastAttempt = -1, finishedAt = -1;
    private string reason = "等待采样", stage = "观察中";
    private JobLease? watched;
    private ulong ownerEpoch, ownerChain;
    private int ownerPid;
    private MemoryCare? lastResult;
    private long bytesBefore, bytesNow, observedAt;
    private const uint GamePagePriority = 4; // MEMORY_PRIORITY_BELOW_NORMAL
    private const long GameHoldMs = 45000;

    private void Explain(string title, string text) { stage = title; reason = text; }

    internal MemoryCare Describe(long now)
    {
        var item = Current(now);
        return new()
        {
            State = item.State, Detail = item.Detail, Target = item.Target, Seconds = item.Seconds,
            BeforeMiB = item.BeforeMiB, NowMiB = item.NowMiB, Match = match.Read(now)
        };
    }

    private MemoryCare Current(long now)
    {
        if (watched != null)
            return Observation(watched, watched.Releasing ? "等待恢复" : wasGame ? "游戏中已调低一档" : "已调低页面优先级",
                watched.Releasing ? "等待 Windows 确认进程设置。" : "影响随后加入的页面。现有内存由 Windows 按需回收。");
        if (lastResult != null && now - finishedAt is >= 0 and <= 30000) return lastResult;
        return new() { State = stage, Detail = reason };
    }

    private MemoryCare Observation(JobLease lease, string state, string detail) => new()
    {
        State = state, Detail = detail, Target = lease.Name,
        BeforeMiB = bytesBefore / 1048576d, NowMiB = bytesNow < 0 ? double.NaN : bytesNow / 1048576d,
        Seconds = (int)Math.Clamp((observedAt - lease.Start) / 1000, 0, 3600)
    };

    internal bool FastExit(BrainConfig config, ulong epoch, int pid, ulong chain, int presenter,
        bool trustworthy, double phi) =>
        watched is { Releasing: false } && (config.DryRun || !config.MemoryShield || epoch != ownerEpoch ||
            pid != ownerPid || wasGame && (!config.Games || !config.GameMemory || !trustworthy ||
            chain != ownerChain || presenter != ownerPid || !(phi is >= 0 and < .02)));

    internal static bool Reduced(long before, long after) =>
        before > 0 && after >= 0 && before - after >= Math.Max(4L << 20, before / 20);

    internal void Prepare(
        Sample s, ProcessBook book, long now, BrainConfig config, bool dryRun, AuthorityState authority,
        bool useBusDisk, ulong diskGen, long diskQpc, double avgDiskQueue, HybridJobScheduler jobs,
        HashSet<(int Pid, long Birth)> sessionExempt, BrainAudit audit, bool cpuFirst)
    {
        mayStart = false;
        Kalman.Update(s.Commit, s.Limit, now);
        if (!Kalman.AlertActive || s.Commit < 75) trendLogged = false;
        s.CommitVelocity = Kalman.VelocityPctPerSec;
        if (Kalman.AlertActive && !trendLogged && s.Commit >= 80 && s.Forecast is > 0 and < 180)
        {
            trendLogged = true;
            audit.Add("MEM_CUSUM", "提交量持续增长", $"已提交 {s.Commit:0.0}%，变化率 {Kalman.VelocityPctPerSec:+0.00;-0.00;0} 个百分点/秒",
                dryRun, [$"CUSUM={Kalman.Cusum:0.00}", $"按近期增速约 {s.Forecast:0} 秒到 95%"]);
        }

        long nowQpc = Stopwatch.GetTimestamp();
        if (!useBusDisk)
        {
            double q = double.IsFinite(s.Disk1Queue) && double.IsFinite(s.Disk2Queue)
                ? Math.Max(s.Disk1Queue, s.Disk2Queue)
                : double.IsFinite(s.Disk1Queue) ? s.Disk1Queue : s.Disk2Queue;
            ObserveDiskSample((ulong)Math.Max(1, now / 1000), nowQpc, nowQpc, Stopwatch.Frequency,
                q, s.Disk1Ops, s.Disk1Ms, s.Disk2Ops, s.Disk2Ms);
        }
        else
        {
            ObserveDiskSample(diskGen, diskQpc, nowQpc, Stopwatch.Frequency,
                avgDiskQueue, s.Disk1Ops, s.Disk1Ms, s.Disk2Ops, s.Disk2Ms);
        }

        match.Observe(s, book, now);
        inGame = s.GameForeground;
        bool active = config.MemoryShield && !s.Paused && !dryRun && authority == AuthorityState.Active &&
            !jobs.Blocked && !jobs.Learning.Invalid && book.Ready && book.ForegroundKnown &&
            !s.Locked && !s.InvalidContext && s.ActivityFresh(now) && book.ActivityCurrent && s.AudioAttributionComplete &&
            (!inGame || config.Games && config.GameMemory);
        double margin = inGame ? GameMemory.Margin(s.Total, s.Commit) : 0;
        bool valid = active && double.IsFinite(margin) && s.Available >= 0 && double.IsFinite(s.Available) &&
            s.Commit is >= 0 and <= 100 && (!inGame || s.Available <= s.Total);
        bool stable = game.Stable(s, inGame && valid && GameMemory.AttributedAudio(s, book.All), now);
        bool context = inGame ? stable : SafeContext(s, now);
        bool pressure = Pressure(valid && context ? s.Available : double.NaN, s.Commit, now, margin);
        bool disk = quietDiskStreak >= 3 && !(s.Disk1Queue >= .30 || s.Disk2Queue >= .30);
        bool priority = cpuFirst || !(s.WorkerCores is >= 0 and < .8) || LearningWindow.IsStuttering(s);
        bool allowed = valid && context && disk && !priority;
        bool low = valid && s.Available < (inGame ? margin : 3.8);
        bool fresh = s.ProcessScanStamp > 0 && now - s.ProcessScanStamp is >= 0 and <= 1500;
        if (!config.MemoryShield || inGame && (!config.Games || !config.GameMemory))
            Explain("未启用", inGame ? "游戏中的内存调整已关闭。" : "内存优先级调整已关闭。");
        else if (s.Paused) Explain("已暂停", "暂停期间保留应用原有的内存设置。");
        else if (dryRun || authority != AuthorityState.Active) Explain("只读", "当前只核对读数，不更改应用设置。");
        else if (!valid) Explain("等待采样", "前台身份、活动来源或物理内存读数不完整。");
        else if (!low) Explain("保持原样", "可用物理内存未低于介入线。提交量偏高时也不会强制清理。");
        else if (!context) Explain("暂缓", inGame ? "等待同一前台游戏稳定 12 秒，并核对音视频活动。" :
            "保护游戏、音视频或当前交互，不改页面优先级。");
        else if (!disk) Explain("等磁盘空闲", "需要连续三次独立的低延迟读数。");
        else if (priority) Explain("优先保帧", "有算力竞争或前台波动，暂缓内存调整。");
        else if (!pressure || pressureSince < 0 || now - pressureSince < 5000)
            Explain("核对余量", "低可用内存需持续至少 5 秒。");
        else if (now < nextAcquire) Explain("间隔观察", "上一轮结束后留出时间检查应用是否重新活跃。");
        else if (!fresh) Explain("等待复查", "取得新的进程读数后再判断。");
        else mayStart = true;

        if (watched == null || watched.Releasing || !jobs.ActiveLeases.Contains(watched)) return;
        var l = watched;
        var row = book.All.GetValueOrDefault(l.Pid);
        bool current = book.Ready && row != null && row.Birth == l.Birth;
        if (current && fresh) { bytesNow = row!.ResidentBytes; observedAt = s.ProcessScanStamp; }
        else if (!current) bytesNow = -1;
        bool front = s.ForegroundPid == l.Pid;
        long age = now - l.Start;
        bool rebound = current && row!.HardFaultsPerSec >= 3;
        bool comparable = allowed && current && fresh && wasGame == inGame && ownerPid == s.ForegroundPid &&
            ownerEpoch == s.FrameEpoch && (!inGame || ownerChain == s.FrameChain) && !front && row!.ResidentBytes >= 0 &&
            row.HasValidCpuDelta && row.Cores is >= 0 and < .02 && row.FaultsPerSec is >= 0 and <= 512 &&
            GameMemory.FamilyQuiet(row, book, s.ForegroundPid, config, sessionExempt);
        bool safe = comparable && row!.ColdSinceMs >= 0 &&
            JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.MemoryShield,
                book.Bus, sessionExempt) == MutationDisposition.Allowed;
        if (Hold(safe, pressure, age, inGame)) return;
        mayStart = false;
        if (dryRun || authority != AuthorityState.Active) return; // ownership handoff belongs to the scheduler
        string cause = !current ? "进程已退出或身份变化" : front ? "应用回到前台" :
            rebound ? "应用读回内存页，提前停止" : !safe ? "应用或运行环境已变化" :
            !pressure ? "可用内存已回升" : "已到本轮观察上限";
        bool verified = comparable && age >= 0 && (rebound
            ? JobSafety.ReboundObservable(row!, book, s.ForegroundPid, config.Whitelist, sessionExempt)
            : safe && Reduced(bytesBefore, bytesNow) && age >= 15000) && JobNative.Inspect(l) == JobResult.Ok;
        if (verified) book.Learning?.MemoryObservation(AdaptivePolicy.KeyForPath(l.Path), rebound, true, now);
        l.Releasing = true;
        releaseReason = cause;
        audit.Add(front ? "MEM_SHIELD_FG" : "MEM_SHIELD_RELEASE", "请求恢复内存优先级", cause, false,
            [bytesNow < 0 ? "当前私有驻留未知" :
                $"私有驻留 {bytesBefore / 1048576d:0.0} → {bytesNow / 1048576d:0.0} MiB，变化可能来自应用自身或系统换页"], l.Name, 1);
        jobs.Drain();
    }

    // Run only after the CPU scheduler has had first refusal. Focus or manual
    // changes may already have withdrawn a hint on the 100 ms fast path.
    internal void Finish(Sample s, ProcessBook book, long now, BrainConfig config, HybridJobScheduler jobs,
        HashSet<(int Pid, long Birth)> sessionExempt, BrainAudit audit)
    {
        if (watched != null)
        {
            if (jobs.ActiveLeases.Contains(watched)) return;
            if (book.Ready && book.All.TryGetValue(watched.Pid, out var ended) && ended.Birth == watched.Birth &&
                s.ProcessScanStamp >= watched.Start && now - s.ProcessScanStamp is >= 0 and <= 1500)
            {
                bytesNow = ended.ResidentBytes;
                observedAt = s.ProcessScanStamp;
            }
            else if (releaseReason == null) bytesNow = -1;
            string why = releaseReason ?? "前台或进程设置发生变化";
            lastResult = Observation(watched, "已结束调整", why + "。");
            finishedAt = now;
            nextAcquire = now + (Reduced(bytesBefore, bytesNow) ? 30000 : 90000);
            watched = null;
            releaseReason = null;
            return;
        }
        if (!mayStart) return;
        mayStart = false;
        if (!jobs.CanTryMemory(now))
        {
            Explain("暂缓", "等待其他调度和恢复操作结束。");
            return;
        }
        if (lastAttempt >= 0 && now - lastAttempt < 3000)
        {
            Explain("等候复查", "刚核对过候选进程，稍后用新样本复查。");
            return;
        }
        lastAttempt = now;
        JobLease? selected = null;
        JobRecord? chosen = null;
        double best = -1;
        foreach (var row in book.All.Values)
        {
            if (!GameMemory.Candidate(row, now, inGame) || jobs.Excluded(row) ||
                !inGame && !Cold(row.HasValidCpuDelta, row.Cores, row.ColdSinceMs, now, row.ResidentBytes)) continue;
            double score = GameMemory.Score(row, now);
            if (score < best || score == best && chosen != null && row.Id >= chosen.Id) continue;
            if (!GameMemory.FamilyQuiet(row, book, s.ForegroundPid, config, sessionExempt) ||
                JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.MemoryShield,
                    book.Bus, sessionExempt) != MutationDisposition.Allowed ||
                book.Learning?.MemoryEligible(row.ImageKey) != true) continue;
            var lease = Proposal(row, inGame, now);
            if (lease == null) continue;
            best = score;
            chosen = row;
            selected = lease;
        }
        if (chosen == null || selected == null)
        {
            Explain("未调整", "没有同时符合私有驻留、空闲时长和应用保护条件的进程。");
            return;
        }

        var leases = jobs.ActiveLeases;
        leases.Add(selected);
        if (!jobs.Save())
        {
            leases.RemoveAt(leases.Count - 1);
            Explain("未调整", "恢复记录未能保存。");
            return;
        }
        bool current = book.Bus == null || book.Bus.Plane3Foreground.TryRead(out var fg) &&
            fg.Pid == s.ForegroundPid && fg.IdentityResolved != 0 && fg.ForegroundEpoch == book.Bus.CurrentForegroundEpoch &&
            fg.ForegroundEpoch == s.FrameEpoch && book.All.TryGetValue(s.ForegroundPid, out var foreground) &&
            foreground.Birth == fg.ProcessBirth;
        var result = current ? JobNative.Apply(selected, s.ForegroundPid, requireNotForeground: true) : JobResult.Manual;
        selected.PendingAcquisition = false;
        if (result == JobResult.Ok && selected.OwnedMask == JobChange.Memory &&
            (selected.Applied & JobChange.Memory) != 0 && jobs.Save())
        {
            watched = selected;
            ownerEpoch = s.FrameEpoch;
            ownerChain = s.FrameChain;
            ownerPid = s.ForegroundPid;
            wasGame = inGame;
            if (inGame) match.CountAction();
            bytesBefore = bytesNow = chosen.ResidentBytes;
            observedAt = s.ProcessScanStamp;
            s.Target = chosen.Name;
            book.Learning!.MemoryObservation(chosen.ImageKey, false, false, now);
            audit.Add("MEM_SHIELD", inGame ? "游戏中保护物理内存" : "保护物理内存",
                $"默认页面优先级 5 → {selected.IntendedMemory}", false,
                [$"空闲 {(now - chosen.ColdSinceMs) / 1000} 秒，私有驻留 {bytesBefore / 1048576d:0.0} MiB",
                    $"可用 {s.Available:0.00} GiB。只影响新加入的页面，未强制移出已有页面。"], chosen.Name, 1);
            return;
        }
        if (selected.Applied != JobChange.None)
        {
            selected.OwnedMask = selected.Applied;
            selected.Releasing = true;
            jobs.Drain();
        }
        else leases.Remove(selected);
        jobs.Save();
        nextAcquire = now + 30000;
        Explain("停止尝试", "前台、进程状态或恢复记录未通过复核。");
    }

    internal static JobLease? Proposal(JobRecord row, bool playing, long now)
    {
        string path = row.ImagePath();
        if (path.Length == 0) return null;
        JobChange read = JobNative.ReadCurrentQos(row.Id, row.Birth, path,
            out uint pri, out uint mem, out uint io, out uint pc, out uint ps);
        if ((read & JobChange.Memory) == 0 || mem != JobNative.DefaultMemory) return null;
        var lease = new JobLease
        {
            Pid = row.Id, Birth = row.Birth, Path = path, Name = row.Name,
            Kind = LeaseKind.MemoryShield, OwnedMask = JobChange.Memory, PendingMask = JobChange.Memory,
            OriginalPriority = pri == 0 ? JobNative.Normal : pri,
            PreviousPriority = pri == 0 ? JobNative.Normal : pri,
            IntendedPriority = pri == 0 ? JobNative.Normal : pri,
            OriginalMemory = mem, PreviousMemory = mem,
            IntendedMemory = playing ? GamePagePriority : JobNative.ShieldMemory,
            OriginalIo = Math.Min(io, 3u), PreviousIo = Math.Min(io, 3u), IntendedIo = Math.Min(io, 3u),
            OriginalPowerCtrl = pc, OriginalPowerState = ps, PreviousPowerCtrl = pc,
            PreviousPowerState = ps, IntendedPowerCtrl = pc, IntendedPowerState = ps,
            Start = now, LastBusy = now, PendingAcquisition = true
        };
        return lease.Valid() ? lease : null;
    }
}
