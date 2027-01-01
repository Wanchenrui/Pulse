#nullable enable
using System;
using System.Collections.Generic;

namespace Pulse;

internal enum SprtDecision : byte
{
    Pending = 0,
    Regressed = 1,
    Accepted = 2,
    Inconclusive = 3,
    Interrupted = 4
}

/// <summary>
/// 47-block disjoint Bernoulli Wald SPRT sequential regression verifier (Contract §5.6).
/// p0=0.04, p1=0.30, alpha=0.01, beta=0.05, Nmax=47 valid 1.0s FrameBlock items
/// (exact Type-I 0.493% &lt;= 1%, Type-II 4.987% &lt;= 5%). Ignores loading-screen/delayed gaps.
/// </summary>
internal sealed class SprtVerifier
{
    internal static readonly double StepHit = Math.Log(0.30 / 0.04);   // +2.0149030205422647
    internal static readonly double StepMiss = Math.Log(0.70 / 0.96);  // -0.3158529494184773
    internal static readonly double UpperA = Math.Log(0.95 / 0.01);    // +4.553876891600541
    internal static readonly double LowerB = Math.Log(0.05 / 0.99);    // -2.9856819377004897
    internal const int MaxBlocks = 47;

    internal bool Active { get; private set; }
    internal double LogLambda { get; private set; }
    internal int Blocks { get; private set; }
    internal double BaselineSlowestMs { get; private set; }
    internal ulong ForegroundEpoch { get; private set; }
    internal ulong LeaseEpoch { get; private set; }
    internal ulong SwapChain { get; private set; }
    internal int Pid { get; private set; }
    internal long Birth { get; private set; }
    internal ThermalStage Stage { get; private set; }
    internal string TargetExe { get; private set; } = "";
    private long lastBlockId = -1;
    private double meanSlow;
    internal string Interruption { get; private set; } = "";
    internal double ObservedLow => Blocks > 0 ? 1000.0 / meanSlow : double.NaN;
    internal SprtDecision Interrupt(string reason)
    {
        Active = false; // keep the counters and identity until the terminal record has been written
        Interruption = reason;
        return SprtDecision.Interrupted;
    }

    internal string Context(ulong epoch, ulong lease, int pid, long birth, ulong chain, ThermalStage stage)
    {
        if (epoch != ForegroundEpoch) return "前台窗口变化";
        if (pid != Pid || birth != Birth) return "进程实例变化";
        if (chain != SwapChain) return "交换链变化";
        if (stage != Stage) return "温控档位变化";
        if (lease != LeaseEpoch) return "调度批次变化";
        return "";
    }


    internal void Start(
        ulong fgEpoch, ulong leaseEpoch, int pid, long birth, ulong swapChain,
        ThermalStage stage, double baselineSlowestMs, string targetExe)
    {
        if (!double.IsFinite(baselineSlowestMs) || baselineSlowestMs <= 0 || pid <= 0 || birth <= 0)
        {
            Reset();
            return;
        }
        Active = true;
        Interruption = "";
        meanSlow = 0;
        LogLambda = 0.0;
        Blocks = 0;
        lastBlockId = -1;
        ForegroundEpoch = fgEpoch;
        LeaseEpoch = leaseEpoch;
        Pid = pid;
        Birth = birth;
        SwapChain = swapChain;
        Stage = stage;
        BaselineSlowestMs = baselineSlowestMs;
        TargetExe = targetExe;
    }

    internal void Reset()
    {
        Active = false;
        LogLambda = 0.0;
        Blocks = 0;
        lastBlockId = -1;
        TargetExe = "";
        Interruption = "";
        meanSlow = 0;
    }

    internal SprtDecision Step(in FrameBlock block, ThermalStage currentStage)
    {
        if (!Active) return SprtDecision.Pending;
        if (block.BlockId <= lastBlockId || block.LeaseEpoch < LeaseEpoch) return SprtDecision.Pending;
        string reason = Context(block.ForegroundEpoch, block.LeaseEpoch, block.Pid, block.Birth, block.SwapChain, currentStage);
        if (reason.Length != 0) return Interrupt(reason);
        if (block.Evidence == FrameEvidence.FrameCapTransition) return Interrupt("帧率上限可能改变");
        if (block.Evidence != FrameEvidence.Valid || block.FrameCount < 20) return SprtDecision.Pending;
        if (!double.IsFinite(block.Slowest1PctMeanMs) || block.Slowest1PctMeanMs <= 0)
            return SprtDecision.Pending;

        lastBlockId = block.BlockId;
        bool exceed = block.Slowest1PctMeanMs > BaselineSlowestMs * 1.1765
            && (block.Slowest1PctMeanMs - BaselineSlowestMs) > 1.5;
        LogLambda += exceed ? StepHit : StepMiss;
        Blocks++;
        meanSlow += (block.Slowest1PctMeanMs - meanSlow) / Blocks;

        if (LogLambda >= UpperA) return SprtDecision.Regressed;
        if (LogLambda <= LowerB) return SprtDecision.Accepted;
        if (Blocks >= MaxBlocks) return SprtDecision.Inconclusive;
        return SprtDecision.Pending;
    }
}

/// <summary>Preserved discrete verifier used by BrainChecks deterministic invariants.</summary>
internal sealed class ClosedLoopVerifier
{
    private static readonly int[] seconds = { 10, 15, 30 };
    internal readonly long Start;
    internal readonly TracePoint Before;
    private readonly int foreground;
    private readonly long foregroundBirth;
    private readonly bool foregroundFrames;
    private int next;
    internal bool Done => next >= seconds.Length;

    internal ClosedLoopVerifier(long now, Sample s, long birth)
    {
        Start = now;
        Before = BrainAudit.Point(s);
        foreground = s.ForegroundPid;
        foregroundBirth = birth;
        foregroundFrames = s.ForegroundFrames;
    }

    internal bool Check(long now, Sample s, long birth, out int at, out bool worse, out string result)
    {
        at = 0; worse = false; result = "";
        if (Done || now - Start < seconds[next] * 1000L) return false;
        at = seconds[next++];
        while (!Done && now - Start >= seconds[next] * 1000L) at = seconds[next++];
        if (!foregroundFrames || !s.ForegroundFrames || foreground <= 0 || s.ForegroundPid != foreground || birth != foregroundBirth || birth <= 0 ||
            Before.Low is not > 0 || !double.IsFinite(s.Low) || s.Low <= 0)
        {
            result = "前台或帧源不可比，仅记录观测值";
        }
        else
        {
            double delta = 100 * (s.Low / Before.Low.Value - 1);
            worse = delta < -15.000001;
            result = $"1% Low {Before.Low.Value:0.#} → {s.Low:0.#} FPS（{delta:+0.0;-0.0;0}%）";
        }
        return true;
    }
}

/// <summary>
/// A 3 s sliding frame window can report one stall on three consecutive 1 Hz ticks.
/// Require disjoint first and last windows for automatic slow-frame decisions only.
/// Use the original capture bounds, not the time a delayed policy thread read them.
/// </summary>
internal struct SlowFrameRun
{
    private ContextIdentity context;
    private FrameStamp first, prior;
    private bool active;
    internal readonly long StartedAt => active ? first.ObservedMs : -1;

    internal bool Update(Sample s, in ContextIdentity id, long now, bool eligible)
    {
        var stamp = new FrameStamp(s, now);
        if (!eligible || !stamp.Valid) { this = default; return false; }
        if (!active || context != id || !stamp.Follows(prior) || prior.CadenceChanged(s) || first.CadenceChanged(s))
        {
            context = id;
            first = stamp;
        }
        active = true;
        prior = stamp;
        return stamp.Disjoint(first);
    }
}

internal struct SustainedPressure
{
    private SlowFrameRun slow;
    private ContextIdentity context;
    private FrameStamp prior;
    private long first;
    private bool active, running, wasCustom;
    internal long StartedAt { get; private set; }
    internal int RequiredMs { get; private set; }
    internal bool Ready { get; private set; }

    // A candidate must witness a full run itself, even when new after the
    // foreground slowdown began. Use capture times for overlapping frame windows.
    internal readonly int CoveredMs(in FrameStamp start) => RequiredMs == 3000
        ? (int)Math.Clamp((prior.Start - start.Published) * 1000d / System.Diagnostics.Stopwatch.Frequency, 0, RequiredMs)
        : (int)Math.Clamp(prior.ObservedMs - start.ObservedMs, 0, RequiredMs);

    internal bool Update(Sample s, in ContextIdentity id, long now, bool eligible, bool custom)
    {
        bool ruleOrHeat = custom || id.Stage != ThermalStage.Normal;
        var stamp = new FrameStamp(s, now);
        if (!eligible || !ruleOrHeat && !stamp.Valid) { this = default; return false; }
        if (running && (custom != wasCustom || id != context || now - prior.ObservedMs is < 500 or > 1800 ||
            !ruleOrHeat && (!stamp.Follows(prior) || prior.CadenceChanged(s)))) this = default;
        bool frames = !ruleOrHeat && LearningWindow.IsStuttering(s);
        // A low-load spike does not count as the first seconds of sustained high
        // game load. The two routes can accumulate in parallel when both apply.
        bool independent = ruleOrHeat || HybridJobScheduler.HighGameLoad(s);
        if (!active) first = now;
        active = independent;
        context = id;
        running = true;
        wasCustom = custom;
        prior = stamp;
        bool repeated = slow.Update(s, id, now, frames);
        StartedAt = frames ? slow.StartedAt : first;
        RequiredMs = frames ? (stamp.Start > 0 ? 3000 : 3600) : independent ? 2000 : 0;
        Ready = frames ? repeated : independent && now - first >= 2000;
        return Ready;
    }
}

// Admission needs sustained demand. Once active, give the same group longer
// to recover from a transient dip. A missing observation is not a CPU reading.
internal struct LowDemandHold
{
    private long since, prior;
    private CandidateLoad group;

    internal bool Update(in CandidateLoad load, long now, bool ordinary)
    {
        if (!ordinary || load.Count <= 0 || load.Key == Guid.Empty || !(load.Cores >= 0) ||
            !double.IsFinite(load.Cores) || WorkerBatches.AtFloor(load.Cores))
        { this = default; return false; }
        if (load.Key != group.Key || load.Count != group.Count || load.Signature != group.Signature ||
            now - prior is < 500 or > 1800) since = now;
        group = load;
        prior = now;
        return now - since >= 4000;
    }
}

internal enum PackingHandoff { Continue, EndComparison, Requalify }

// A single priority hint can satisfy a rule and heat at the same time.
// Removing just one request must not turn it off or restart its original timer.
internal readonly record struct PackingSource(bool Rule, bool Heat)
{
    internal bool Special => Rule || Heat;
    internal string Description => (Rule, Heat) switch
    {
        (true, true) => "自定义规则和温控同时请求让路",
        (false, true) => "温控请求后台让路",
        (true, false) => "自定义规则请求后台让路",
        _ => "自动判断前台竞争"
    };
    internal PackingHandoff To(in PackingSource next, bool verifiedSoft)
    {
        if (Special == next.Special) return PackingHandoff.Continue;
        return next.Special && verifiedSoft ? PackingHandoff.EndComparison : PackingHandoff.Requalify;
    }
}

// Only a non-urgent, measurable high-load request may wait for a baseline.
// The cap belongs to the opportunity, not to the current winning candidate.
// A change in ranking between two ready groups cannot extend it.
internal struct BaselineWait
{
    internal const int BudgetMs = 2000;
    private ContextIdentity context;
    private long started;
    private int observations;
    internal readonly bool Waiting => observations > 0;
    internal readonly bool Applies(in ContextIdentity id) => Waiting && context == id;
    internal readonly int Elapsed(long now) => (int)Math.Clamp(now - started, 0, BudgetMs);
    internal bool Hold(in ContextIdentity id, long now)
    {
        if (!Applies(id) || now < started)
        {
            context = id;
            started = now;
            observations = 0;
        }
        return ++observations <= 2 && Elapsed(now) < BudgetMs;
    }
}

// Keep the original, unmodified reference even if the diagnostic verifier
// rebases later. Declining to score does not authorize an indefinite hint.
internal struct ComparisonGuard
{
    private FrameStamp reference;
    private double gpu, rate;
    private long uncertainSince;
    private bool armed;

    internal void Arm(Sample s, long now)
    {
        reference = new FrameStamp(s, now);
        gpu = s.Gpu;
        rate = s.Down;
        uncertainSince = -1;
        armed = true;
    }
    internal string StopReason(Sample s, long now, bool ordinary, bool lost)
    {
        if (!armed || !ordinary) { uncertainSince = -1; return ""; }
        if (now < reference.ObservedMs) return "采样时钟回退";
        string issue = !LearningWindow.HasTiming(s) ? "前台帧读数不足" :
            LearningWindow.Confounded(s) ? "外部干扰持续存在" :
            LearningWindow.ChangedWorkload(s, reference, gpu, rate);
        if (issue.Length == 0) uncertainSince = -1;
        else if (uncertainSince < 0 || now < uncertainSince) uncertainSince = now;
        else if (now - uncertainSince >= 3000) return issue;
        return lost && now - reference.ObservedMs >= 10000 ? "缺少可比较的调整前后样本" : "";
    }
}

// Two independent runs use this clock: continuous conflict before a priority
// correction, then a new baseline for the safety fuse while it is in effect.
internal struct PriorityRun
{
    private ContextIdentity context;
    private FrameStamp first, prior;
    private double initialTail;
    internal readonly bool Started => context.Pid > 0;
    internal static bool Signal(Sample s, in ContextIdentity id) =>
        id.Pid == s.ForegroundPid && id.Pid > 0 && id.Birth > 0 && id.Epoch != 0 && id.Chain != 0 &&
        (id.Presenter <= 0 || id.Presenter == id.Pid || id.PresenterBirth > 0) &&
        s.PCore >= 55 && LearningWindow.IsStuttering(s) && !LearningWindow.Confounded(s) &&
        double.IsFinite(LearningWindow.Tail(s)) && new FrameStamp(s, 0).Valid;

    internal readonly bool SameSource(Sample s, in ContextIdentity id) => Started && context == id &&
        !first.CadenceChanged(s) && !prior.CadenceChanged(s);

    internal bool Advance(Sample s, in ContextIdentity id, long now)
    {
        var stamp = new FrameStamp(s, now);
        bool same = SameSource(s, id) && stamp.Follows(prior);
        if (!same)
        {
            first = stamp;
            context = id;
            initialTail = LearningWindow.Tail(s);
        }
        prior = stamp;
        return same;
    }

    internal bool Retain(Sample s, in ContextIdentity id, long now, bool scan)
    {
        if (!SameSource(s, id) || now < first.ObservedMs || now - first.ObservedMs >= 60000 ||
            LearningWindow.Severe(initialTail, s)) return false;
        return !scan || Advance(s, id, now);
    }
    internal readonly bool SevereFast(in FastTelemetryPlane fast, long now) =>
        Started && now >= first.ObservedMs && AdaptivePolicy.SevereFast(fast, context, initialTail);
}

/// <summary>
/// Two-stage, reversible foreground arbitration. A learned preference never bypasses
/// the identity, age, media, recent-focus, WAL or measured-pressure boundaries.
/// Stronger CPU sets and optional CPU limits require positive local evidence.
/// </summary>
internal sealed class HybridJobScheduler : IDisposable
{
    private readonly uint[] eSets;
    private ulong borrowedMask;

    // Use the busiest SMT sibling as the load of a physical P core. Keep at least two P cores
    // entirely outside the borrowed set. Never assume logical numbering or SMT width.
    internal static unsafe uint[] SelectSpillover(TopologySnapshot topology, FastTelemetryPlane fast, out ulong mask)
    {
        mask = 0;
        if (!topology.HasHeterogeneousCores || topology.PhysicalPCoreCount <= 2 || fast.CoreCount != topology.LogicalProcessorCount)
            return [];
        Span<float> maximum = stackalloc float[64];
        maximum.Fill(-1);
        foreach (var e in topology.Entries)
        {
            if (e.EfficiencyClass != topology.MaxEfficiencyClass) continue;
            int index = e.LogicalIndex;
            if (index >= fast.CoreCount || index >= 64 || e.CoreIndex >= 64) return [];
            float load = fast.CoreLoads[index];
            if (!float.IsFinite(load) || load < 0 || fast.CoreParked[index] != 0) load = 101;
            maximum[e.CoreIndex] = Math.Max(maximum[e.CoreIndex], load);
        }
        int n = Math.Min(2, topology.PhysicalPCoreCount - 2);
        for (int k = 0; k < n; k++)
        {
            int id = -1;
            for (int i = 0; i < maximum.Length; i++)
                if (maximum[i] is >= 0 and < 25 && (id < 0 || maximum[i] < maximum[id])) id = i;
            if (id < 0) break;
            maximum[id] = 102;
            foreach (var e in topology.Entries)
                if (e.EfficiencyClass == topology.MaxEfficiencyClass && e.CoreIndex == id)
                    mask |= 1UL << e.LogicalIndex;
        }
        if (mask == 0) return [];
        var selected = new List<uint>(topology.ECoreSets);
        foreach (var e in topology.Entries)
            if (e.EfficiencyClass == topology.MaxEfficiencyClass && (mask & (1UL << e.LogicalIndex)) != 0)
                selected.Add(e.CpuSetId);
        selected.Sort();
        return selected.ToArray();
    }

    internal static unsafe bool BorrowedBusy(ulong mask, FastTelemetryPlane fast)
    {
        if (mask == 0 || fast.CoreCount is <= 0 or > 64) return true;
        while (mask != 0)
        {
            int i = System.Numerics.BitOperations.TrailingZeroCount(mask);
            if (i >= fast.CoreCount || fast.CoreParked[i] != 0 || !float.IsFinite(fast.CoreLoads[i])
                || fast.CoreLoads[i] is < 0 or >= 70) return true;
            mask &= mask - 1;
        }
        return false;
    }
    private readonly List<JobLease> leases = new(LeaseStore.Limit);
    // Serialize adjustments: each comparison belongs to exactly one batch and one stable context.
    private ClosedLoopVerifier? review;
    private long batchStart = -1, stableSince = -1, lastValidBlock;
    private ulong reviewEpoch, reviewChain, reviewLease;
    private ThermalStage reviewStage;
    private int reviewPid;
    private long reviewBirth;
    private bool rearm, rebased, sequentialDone;
    private readonly Predicate<JobRecord> excludedCandidate;
    private long lastScanEpochTick = -1, calmSince = -1;
    private SustainedPressure pressure;
    private LowDemandHold lowDemand;
    private BaselineWait baselineWait;
    private ComparisonGuard comparison;
    private PackingSource packingSource;
    private bool priorSimulation, sharedBatch;
    private ulong stableEpoch;
    private SlowFrameRun governorPressure;
    private PriorityRun priorityEvidence, priorityReview;
    private int priorityObserved = -1;
    private double baselineFps;
    private string reviewName = "";
    private int reviewCount;
    private readonly Dictionary<int, long> manual = new();
    private readonly List<int> expired = new();
    private readonly WorkerBatches batches = new();
    internal readonly LeaseStore Journal;
    internal readonly HashSet<(int Pid, long Birth)> HealedInstances = new();
    internal readonly SprtVerifier Sprt = new();
    internal readonly JobGovernor Governor;
    internal readonly AdaptivePolicy Learning;
    private readonly PlaybackGuard playback = new();
    private ulong activeEpoch;
    internal bool FastRegression(in FastTelemetryPlane fast, long now)
    {
        if (!authorityAcquired || leases.Count == 0) return false;
        bool secondary = playback.Fast(fast, now);
        if (!secondary && !Learning.SevereFast(fast, now) && !priorityReview.SevereFast(fast, now)) return false;
        ReleaseByKind(LeaseKind.Packing | LeaseKind.AntiHijack, secondary
            ? "后台播放应用慢帧突增，撤回让路且不计入学习"
            : "同一前台的慢帧突增，撤回后台让路");
        nextAcquire = now + 30000;
        return true;
    }

    internal bool FastConflict(ulong epoch, int foreground)
    {
        if (!authorityAcquired || leases.Count == 0) return false;
        foreach (var l in leases)
        {
            if (l.Releasing || l.PendingAcquisition) continue;
            if (foreground <= 0 || (l.Kind == LeaseKind.QosHeal ? l.Pid != foreground : l.Pid == foreground) ||
                l.Kind != LeaseKind.MemoryShield && activeEpoch != 0 && activeEpoch != epoch)
                return true;
        }
        return false;
    }
    private readonly BrainAudit audit;
    private readonly AutoQuarantine quarantine;
    private SeqLockBus? bus;

    private long nextAcquire, nextRetry, lastPreview = -1;
    private long spilloverReadySince = -1, spilloverCooldownUntil;
    private ulong lastFgEpoch;
    private int previewed;
    private bool dirty, spilloverActive, spilloverRetracting, authorityAcquired;
    private string previewName = "";
    private ulong leaseEpoch = 1;

    internal bool Blocked => Journal.Blocked || quarantine.Failed || Governor.Blocked;
    internal bool Pending
    {
        get
        {
            foreach (var l in leases) if (l.Releasing) return true;
            return false;
        }
    }
    internal int EfficiencyCount => eSets.Length;
    internal int Count => leases.Count;
    internal List<JobLease> ActiveLeases => leases;
    internal readonly record struct Counts(int Active, int Packing, int Anti, int Memory, int Pending);
    internal static Counts Tally(List<JobLease> items)
    {
        int active = 0, packing = 0, anti = 0, memory = 0, pending = 0;
        foreach (var item in items)
        {
            if (item.Releasing || item.PendingAcquisition || item.OwnedMask == JobChange.None) { pending++; continue; }
            active++;
            if ((item.Kind & LeaseKind.Packing) != 0) packing++;
            if ((item.Kind & LeaseKind.AntiHijack) != 0) anti++;
            if ((item.Kind & LeaseKind.MemoryShield) != 0) memory++;
        }
        return new(active, packing, anti, memory, pending);
    }
    internal Counts Live => Tally(leases);
    internal int AntiHijackCount => Live.Anti;
    internal bool Rechecking => rearm;
    internal double ActiveRisk { get; private set; }
    internal bool SpilloverActive => spilloverActive;
    internal double MaxUtilityRisk { get; private set; }
    internal string State { get; private set; } = "";
    internal bool Warning => Blocked || dirty || Pending;
    internal ulong LeaseEpoch => leaseEpoch;

    internal HybridJobScheduler(string folder, BrainAudit audit)
    {
        this.audit = audit;
        excludedCandidate = Excluded;
        eSets = JobNative.EfficiencySets();
        Journal = new LeaseStore(folder);
        quarantine = new AutoQuarantine(folder);
        Governor = new JobGovernor(folder, audit);
        Learning = new AdaptivePolicy(folder, audit);
        // Zero constructor mutations: read-only WAL load only.
        if (!Journal.Load(leases, HealedInstances))
            audit.Add("WAL_INVALID", "冻结新调度", Journal.SchemaUnknown ? "恢复记录版本未知" : "恢复记录不可核验",
                false, ["保留原记录，跳过可能不安全的进程变更"]);
    }

    internal void AttachBus(SeqLockBus? b)
    {
        bus = b;
        Governor.AttachBus(b);
        if (bus != null) bus.CurrentLeaseEpoch = leaseEpoch;
    }

    private void BumpLeaseEpoch()
    {
        leaseEpoch++;
        if (bus != null) bus.CurrentLeaseEpoch = leaseEpoch;
    }

    internal bool Save()
    {
        if (!authorityAcquired || Journal.Blocked) return false;
        dirty = !Journal.Save(leases, HealedInstances);
        return !dirty;
    }

    /// <summary>Authorized startup recovery for stale WAL leases left behind by an abrupt crash.</summary>
    internal void RecoverStartupLeases()
    {
        if (Journal.Blocked) return;
        authorityAcquired = true;
        if (Journal.SkippedExempt > 0)
        {
            audit.Add("WAL_EXEMPT", "跳过新版豁免目标", "不再接管旧记录中的受保护进程", false,
                ["已有进程级提示随相应进程退出失效"], amount: Journal.SkippedExempt);
            if (leases.Count == 0) Save();
        }
        if (leases.Count == 0) return;
        Release("启动时恢复上次未结束的任务租约");
    }

    internal void Release(string reason)
    {
        packingSource = default;
        priorityReview = default;
        comparison = default;
        baselineWait = default;
        playback.Clear();
        Learning.Stop(reason);
        activeEpoch = 0;
        batches.Clear();
        StopReview(reason, false);
        previewed = 0;
        spilloverActive = false;
        spilloverRetracting = false;
        spilloverReadySince = -1;
        if (!authorityAcquired) return; // Observer cold-start must never mutate historical WAL or processes.
        Governor.ClearAndDisable("");
        if (leases.Count == 0) { if (dirty) Save(); return; }
        int total = leases.Count;
        string name = leases[0].Name;
        bool retry = Pending;
        foreach (var l in leases) l.Releasing = true;
        Drain();
        BumpLeaseEpoch();
        if (!retry || total != leases.Count)
            audit.Add("LEASE_RELEASE", "结束后台让路",
                leases.Count == 0 ? "不再持有租约" : $"仍有 {leases.Count} 个等待恢复", false,
                [reason, "仅还原仍匹配本次 3 值 WAL 记录的字段"], name, total);
    }

    internal void Drain()
    {
        if (!authorityAcquired) return;
        bool changed = false;
        for (int i = leases.Count - 1; i >= 0; i--)
        {
            var l = leases[i];
            if (!l.Releasing) continue;
            if (l.PendingAcquisition)
            {
                l.OwnedMask = l.Applied | l.PendingMask;
                l.PendingAcquisition = false;
                if (l.OwnedMask == JobChange.None) { leases.RemoveAt(i); changed = true; continue; }
            }
            var original = l.OwnedMask;
            if (JobNative.Restore(l) == JobResult.Retry)
            {
                if (l.OwnedMask != original) changed = true;
                continue;
            }
            leases.RemoveAt(i);
            changed = true;
        }
        if (changed || dirty) Save();
    }

    private static string FormatLeaseKind(LeaseKind kind)
    {
        var parts = new List<string>(3);
        if ((kind & LeaseKind.Packing) != 0) parts.Add("后台打包");
        if ((kind & LeaseKind.AntiHijack) != 0) parts.Add("抢占限制");
        if ((kind & LeaseKind.MemoryShield) != 0) parts.Add("内存保护");
        return parts.Count == 0 ? "调度租约" : string.Join("/", parts);
    }

    internal void ReleaseByKind(LeaseKind kind, string reason)
    {
        if (!authorityAcquired || kind == LeaseKind.None || leases.Count == 0) return;
        bool any = false;
        foreach (var l in leases)
        {
            if (l.Releasing || (l.Kind & kind) == 0) continue;
            l.Releasing = true;
            any = true;
        }
        if (!any) return;
        if ((kind & LeaseKind.AntiHijack) != 0)
        {
            priorityReview = default;
            if (Live.Packing == 0) activeEpoch = 0;
        }
        if ((kind & (LeaseKind.Packing | LeaseKind.AntiHijack)) != 0) playback.Clear();
        if ((kind & LeaseKind.Packing) != 0)
        {
            packingSource = default;
            comparison = default;
            baselineWait = default;
            Learning.Stop(reason);
            activeEpoch = 0;
            batches.Clear();
            StopReview(reason, false);
            previewed = 0;
            spilloverActive = false;
            spilloverRetracting = false;
            spilloverReadySince = -1;
            Governor.ClearAndDisable("");
        }
        Drain();
        BumpLeaseEpoch();
        audit.Add("LEASE_RELEASE", "结束部分调度租约", FormatLeaseKind(kind), false, [reason]);
    }

    internal void ResetLearning(long now)
    {
        // Never erase the restoration journal. Existing adaptive interventions are released
        // through the same verified path as a manual rollback, including pending retries.
        if (authorityAcquired) ReleaseByKind(LeaseKind.Packing, "重置学习，结束后台计算调整");
        batches.Clear();
        playback.Clear();
        pressure = default;
        governorPressure = default;
        nextAcquire = Math.Max(nextAcquire, now + 15000);
        Learning.ResetLearning(now);
    }

    /// <summary>100 ms fast-plane spillover retraction (&lt;200 ms latency target). Retries until all leases confirm retract.</summary>
    internal bool FastRetractSpillover(double pCorePct, double phiStutter, ulong fgEpoch, ThermalStage thermalStage, bool enabled, long now)
    {
        bool fgChanged = lastFgEpoch != 0 && fgEpoch != 0 && fgEpoch != lastFgEpoch;
        lastFgEpoch = fgEpoch;
        if (fgChanged && Governor.Active) Governor.ClearAndDisable("前台已变化，解除限速");
        if (!authorityAcquired || !spilloverActive) return false;
        if (fgChanged)
        {
            ReleaseByKind(LeaseKind.Packing, "切换前台，直接恢复后台进程的原始设置");
            return true;
        }
        bool mustRetract = spilloverRetracting || !enabled || thermalStage > ThermalStage.Normal
            || !double.IsFinite(pCorePct) || pCorePct >= 50.0 || phiStutter != 0.0
            || bus == null || !bus.Plane1Fast.TryRead(out var fast) || BorrowedBusy(borrowedMask, fast);
        if (!mustRetract) return false;
        spilloverRetracting = true;

        bool allRetracted = true;
        foreach (var l in leases)
        {
            if (l.Releasing || (l.Kind & LeaseKind.Packing) == 0 || (l.OwnedMask & JobChange.CpuSets) == 0) continue;
            var res = JobNative.RetargetCpuSets(l, eSets, () => Save(), out _);
            if (res == JobResult.Ok) continue;
            if (res is JobResult.Gone or JobResult.Manual)
            {
                if (res == JobResult.Manual) manual[l.Pid] = l.Birth;
                ReleaseByKind(LeaseKind.Packing, "任务身份或核心设置已变，停止调整");
                return true;
            }
            allRetracted = false;
        }
        if (!allRetracted)
        {
            Save();
            return false; // stay spilloverActive=true & spilloverRetracting=true so next 100 ms FastTick retries
        }
        spilloverActive = false;
        spilloverRetracting = false;
        spilloverReadySince = -1;
        spilloverCooldownUntil = now + 5000;
        BumpLeaseEpoch();
        StopReview("CPU 集合变化", true);
        audit.Add("SPILLOVER_RETRACT", "收回 E 核溢出", "快速切回纯 E 核集合", false,
            [$"U_P={pCorePct:0}% · Φ={phiStutter:0.000} · G{(int)thermalStage}", "5 秒冷却防震荡"]);
        return true;
    }

    internal static double ComputeUtilityRisk(double cores, bool gameForeground, double phiStutter, bool eligible)
    {
        if (!eligible || !double.IsFinite(cores) || cores <= 0) return 0.0;
        double u = Math.Clamp(cores, 0.0, 1.0);
        double cfg = gameForeground ? 1.0 : 0.65;
        if (!double.IsFinite(phiStutter)) phiStutter = 0;
        return Math.Clamp(u * cfg * (1.0 + 1.5 * Math.Max(0.0, phiStutter)), 0.0, 1.0);
    }

    private static double ForegroundLoad(Sample s) => double.IsFinite(s.PCore) ? s.PCore : s.Cpu;
    internal static bool HighGameLoad(Sample s) => s.GameForeground && ForegroundLoad(s) >= 65;

    internal static bool PermitBatch(Sample s, double score, ThermalStage stage, bool custom) =>
        Obstacle(s, score, stage, custom).Length == 0;

    // Explain the very same decision used by admission. Do not derive a second
    // approximation in Studio from rounded percentages or delayed history.
    internal static string Obstacle(Sample s, double score, ThermalStage stage, bool custom)
    {
        if (s.Locked) return "屏幕已锁定或关闭";
        if (s.InvalidContext) return "前台窗口已变，等待重新核对";
        if (s.AudioGlitch) return "检测到音频中断，停下进程调整";
        if (s.HardwareNoise) return "检测到硬件异常，停下进程调整";
        if (score <= 0 || !double.IsFinite(score)) return "没有符合条件的后台任务";
        if (custom || stage >= ThermalStage.Mild) return "";
        if (s.IsLoadingScreen) return "正在加载，跳过这段帧时间";
        if (s.FrameTimingExpired) return "前台帧读数已过期，等待下次采样";
        if (!LearningWindow.HasTiming(s)) return s.MediaForeground ? "播放帧不足，等待可比的 P99" : "前台帧不足，等待可比的读数";
        if (LearningWindow.Confounded(s))
            return s.Remote ? "远程会话中不判断本机帧率" :
                s.Dpc >= 10 ? "驱动延迟处理占用较高" :
                s.MediaForeground && (s.Loss >= 2 || s.ProxyLoss >= 2 || s.Jitter >= 70 || s.ProxyJitter >= 70)
                    ? "网络有丢包或抖动，暂缓 CPU 调整" :
                s.NvEnc >= 1 && s.EncodePids.Length == 0 ? "视频编码进程尚未确认" : "磁盘排队时间较长";
        bool stutter = LearningWindow.IsStuttering(s);
        // A high all-core average from background E cores alone is not P-core contention.
        double foregroundLoad = ForegroundLoad(s);
        if (!double.IsFinite(foregroundLoad)) return "等待读取 CPU 负载";
        if (!stutter && !HighGameLoad(s)) return "前台帧时间平稳，保留后台算力";
        if (s.Gpu >= 97 && foregroundLoad < 65) return "GPU 接近满载，CPU 仍有余量";
        if (foregroundLoad < 30 || !s.GameForeground && foregroundLoad < 55)
            return "前台出现慢帧，CPU 仍有余量";
        return score >= (stutter ? .32 : .45) ? "" : "这批任务对前台的影响有限";
    }

    internal static void Competition(Sample s, string state, string reason, int observed = 0, int needed = 0)
    {
        s.CompetitionState = state;
        s.CompetitionReason = reason;
        s.CompetitionMs = observed;
        s.CompetitionRequiredMs = needed;
    }

    private void InitialCompetition(Sample s, BrainConfig config, long now, bool paused, bool unknown,
        bool requested, bool custom, ThermalStage stage)
    {
        if (paused) { Competition(s, "off", "已暂停进程让路"); return; }
        if (s.Locked) { Competition(s, "off", "屏幕已锁定或关闭"); return; }
        if (unknown) { Competition(s, "guarded", "等待核对前台窗口和进程"); return; }
        if (!s.ActivityFresh(now)) { Competition(s, "guarded", "音视频活动读数已过期"); return; }
        if (Learning.Invalid) { Competition(s, "guarded", "学习记录无法核验，保留进程原设置"); return; }
        if (!requested)
        {
            if (s.Scene == "Idle") { Competition(s, "idle", "电脑空闲，未请求让路"); return; }
            if (!(s.GameForeground ? config.Games : s.MediaForeground ? config.Media : config.Daily))
            { Competition(s, "off", "当前场景的自动让路已关闭"); return; }
        }
        string issue = Obstacle(s, 1, stage, custom);
        if (s.AudioGlitch || s.HardwareNoise || (!custom && stage == ThermalStage.Normal &&
            (s.IsLoadingScreen || LearningWindow.Confounded(s))))
        { Competition(s, "guarded", issue); return; }
        if (!double.IsFinite(s.WorkerCores)) { Competition(s, "guarded", "等待两次进程采样"); return; }
        if (!WorkerBatches.AtFloor(s.WorkerCores) && !LearningWindow.IsStuttering(s))
        { Competition(s, "idle", "后台计算合计不到 0.8 核"); return; }
        if (issue.Length > 0)
        {
            Competition(s, LearningWindow.HasTiming(s) ? "idle" : "guarded", issue);
            return;
        }
        Competition(s, "idle", requested ? "没有持续占用 0.8 核的同组任务" : "当前场景没有让路请求");
    }

    internal void DescribeCompetition(Sample s, long now, bool blocked)
    {
        if (blocked || Blocked || Learning.Invalid)
        { Competition(s, "guarded", "当前只能观察，保留原设置"); return; }
        if (Pending || dirty)
        { Competition(s, "guarded", "正在核对恢复结果，暂停新调整"); return; }
        foreach (var item in leases)
        {
            if (item.Releasing || item.PendingAcquisition || item.OwnedMask == JobChange.None ||
                (item.Kind & (LeaseKind.Packing | LeaseKind.AntiHijack)) == 0) continue;
            s.Target = item.Name;
            Competition(s, "active", Governor.Active ? "后台 CPU 上限已生效" :
                (item.Kind & LeaseKind.AntiHijack) != 0 ? "已把持续抢占的后台任务调回正常优先级" :
                (item.OwnedMask & JobChange.CpuSets) != 0 ? "后台转用能效核，正在核对前台表现" :
                packingSource.Special ? packingSource.Description + "，已临时降低后台优先级" :
                sharedBatch ? "同一组编译任务已临时降低优先级" : "已临时降低后台任务的 CPU 优先级");
            return;
        }
        if (now < nextAcquire && s.CompetitionState is "idle" or "watching" or "ready")
            Competition(s, "cooldown", "暂缓下一轮调整，让负载恢复稳定");
    }

    private void Watch(Sample s, ProcessBook book, string[] whitelist, HashSet<(int Pid, long Birth)>? sessionExempt,
        long now, bool scan)
    {
        bool revoked = false;
        foreach (var l in leases)
        {
            if (l.Releasing || !scan && (l.Kind & (LeaseKind.Packing | LeaseKind.AntiHijack)) == 0) continue;
            if (!book.All.TryGetValue(l.Pid, out var row) || row.Birth != l.Birth)
            {
                l.Releasing = revoked = true;
                continue;
            }
            MutationPurpose purpose = (l.Kind & LeaseKind.Packing) != 0 ? MutationPurpose.Packing
                : (l.Kind & LeaseKind.AntiHijack) != 0 ? MutationPurpose.AntiHijack
                : (l.Kind & LeaseKind.QosHeal) != 0 ? MutationPurpose.QosHeal
                : MutationPurpose.MemoryShield;
            if (JobSafety.CheckMutation(row, book, s.ForegroundPid, whitelist, purpose, book.Bus, sessionExempt) != MutationDisposition.Allowed
                || (l.OwnedMask & JobChange.CpuSets) != 0 && !JobSafety.StrongCandidate(row)
                || sharedBatch && (l.Kind & LeaseKind.Packing) != 0 && !JobSafety.CompilerLeaf(row)
                || quarantine.Contains(l.Name))
            {
                audit.Add("GUARD_TREE", "撤销后台让路", "身份、豁免、活动进程或前台条件已改变",
                    false, [$"PID {l.Pid} · 立即退出调度"], l.Name, 1);
                l.Releasing = revoked = true;
                continue;
            }
            // Audio activity, new exclusions, visibility and recent focus are
            // refreshed on cached ticks too. A native inspection can wait.
            if (!scan) continue;
            if ((l.Kind & (LeaseKind.Packing | LeaseKind.AntiHijack)) != 0)
            {
                if (row.Cores >= .10) l.LastBusy = now;
                if (now - l.LastBusy >= 15000)
                {
                    l.Releasing = true;
                    audit.Add("GUARD_IDLE", "撤销后台让路", "后台任务已转入低负载", false, ["占用低于 0.1 核至少 15 秒"], l.Name, 1);
                    continue;
                }
            }
            var state = JobNative.Inspect(l);
            if (state == JobResult.Ok) continue;
            if (state == JobResult.Manual)
            {
                manual[l.Pid] = l.Birth;
                audit.Add("GUARD_USER", "停止接管进程", "外部修改优先", false,
                    [$"PID {l.Pid} · 当前进程生命周期内不再接管"], l.Name, 1);
            }
            l.Releasing = true;
        }
        if (!scan && !revoked) return;
        foreach (var l in leases) if (quarantine.Contains(l.Name)) l.Releasing = true;

        if (sharedBatch && leases.Exists(static l => l.Releasing && (l.Kind & LeaseKind.Packing) != 0))
        {
            // The admission depended on the group. Do not leave small workers
            // individually constrained after a sibling exits or becomes protected.
            ReleaseByKind(LeaseKind.Packing, "同组编译任务已变化，恢复其余任务");
            nextAcquire = Math.Max(nextAcquire, now + 5000);
        }

        if (review != null || rearm)
        {
            int survivors = BatchCount();
            if (survivors == 0) StopReview("受测任务已结束", false);
            else if (review != null && survivors != reviewCount) StopReview("受测任务数量变化", true);
        }

        if (Pending || dirty)
        {
            int total = leases.Count;
            Drain();
            if (leases.Count < total)
            {
                BumpLeaseEpoch();
                audit.Add("LEASE_RESTORED", "完成恢复核验", "租约已解除或进程已退出", false, ["不覆盖程序此后自行修改的值"], amount: total - leases.Count);
            }
        }
    }

    private int BatchCount()
    {
        int count = 0;
        foreach (var l in leases)
            if (!l.Releasing && l.Start == batchStart && (l.Kind & LeaseKind.Packing) != 0) count++;
        return count;
    }

    private void StopReview(string reason, bool retry)
    {
        if (Sprt.Active || Sprt.Interruption.Length > 0)
        {
            audit.Add("SPRT_INTERRUPTED", "序贯核验中断", reason, false,
                [$"blocks={Sprt.Blocks}/47", $"Λ={Sprt.LogLambda:0.000}", rebased ? "调度内观察" : "调度前基线"],
                Sprt.TargetExe, reviewCount, review?.Before, BlockPoint());
        }
        else if (review != null)
            audit.Add("VERIFY_INTERRUPTED", "分时复核中断", reason, false, ["跨场景不作判断"], reviewName, reviewCount, review.Before);
        Sprt.Reset();
        review = null;
        stableSince = -1;
        rearm = retry && batchStart >= 0 && BatchCount() > 0;
        if (!rearm) batchStart = -1;
    }

    private TracePoint? BlockPoint() => Sprt.Blocks > 0 && double.IsFinite(Sprt.ObservedLow)
        ? new TracePoint { Low = Math.Round(Sprt.ObservedLow, 2) } : null;

    private void RollBackBatch(string rule, string evidence, TracePoint? after, long now)
    {
        playback.Clear();
        Learning.Stop("调度后帧时间出现退化");
        bool escalated = quarantine.RecordSprtTrip(reviewName);
        Governor.ClearAndDisable("受测批次退化，解除限速");
        foreach (var l in leases)
            if (!l.Releasing && l.Start == batchStart && (l.Kind & LeaseKind.Packing) != 0) l.Releasing = true;
        Drain();
        BumpLeaseEpoch();
        nextAcquire = now + 5000;
        audit.Add(rule, "检测到慢帧退化，申请撤回本批次", escalated ? "重复触发，隔离 24 小时" : "首次触发，冷却 5 分钟",
            false, [evidence, rebased ? "调度内新基线，仅作保护" : "同前台同档位观测，不能证明因果",
            Pending ? "仍有字段等待恢复" : "恢复核验完成"], reviewName, reviewCount, review?.Before, after);
        review = null;
        Sprt.Reset();
        StopReview("", false);
    }

    internal static bool PossibleCap(double before, double fps, double p50, double p95)
    {
        // A new tightly paced cadence can be an upward or downward cap change.
        // Custom limits (e.g. 237 on a 240 Hz display) need no list of presets.
        return before is >= 18 and <= 2000 && fps is >= 18 and <= 2000 &&
            Math.Min(before, fps) < .90 * Math.Max(before, fps) && p50 > 0 &&
            p95 >= p50 && p95 <= p50 * 1.06 && Math.Abs(p50 * fps - 1000) < 35;
    }

    private void BeginReview(long now, Sample s, long birth, ulong epoch, ulong chain, ThermalStage stage, bool fresh)
    {
        review = new ClosedLoopVerifier(now, s, birth);
        reviewEpoch = epoch; reviewChain = chain; reviewStage = stage; reviewLease = leaseEpoch;
        reviewPid = s.ForegroundPid; reviewBirth = birth; baselineFps = s.Fps;
        reviewCount = BatchCount();
        lastValidBlock = now;
        rearm = false; rebased = fresh; sequentialDone = false;
        if (bus != null && s.ComparableFrames && chain != 0 && birth > 0 && epoch != 0)
        {
            while (bus.TryDequeueFrameBlock(out _)) { }
            Sprt.Start(epoch, leaseEpoch, s.ForegroundPid, birth, chain, stage, 1000.0 / s.Low, reviewName);
        }
        if (fresh) audit.Add("VERIFY_RESTART", "重新建立稳定基线", "只验证后续是否退化", false,
            ["原比较已中断，不沿用原始帧样本"], reviewName, reviewCount, review.Before);
    }

    private void ReviewTick(Sample s, long now, long birth, ulong epoch, ulong chain, ThermalStage stage)
    {
        bool different = epoch != reviewEpoch || chain != reviewChain || stage != reviewStage
            || leaseEpoch != reviewLease || s.ForegroundPid != reviewPid || birth != reviewBirth;
        if (review != null && different)
            StopReview(Sprt.Active ? Sprt.Context(epoch, leaseEpoch, s.ForegroundPid, birth, chain, stage) : "复核环境变化", true);
        if (rearm)
        {
            if (!s.ComparableFrames || chain == 0 || birth <= 0 || BatchCount() == 0)
            {
                stableSince = -1;
                return;
            }
            if (different || stableSince < 0)
            {
                stableSince = now; reviewEpoch = epoch; reviewChain = chain; reviewStage = stage;
                reviewLease = leaseEpoch; reviewBirth = birth; reviewPid = s.ForegroundPid;
            }
            else if (now - stableSince >= 4000) BeginReview(now, s, birth, epoch, chain, stage, true);
            return;
        }
        if (review == null) return;
        if (PossibleCap(baselineFps, s.Fps, s.P50, s.P95)) { StopReview("疑似切换到固定帧率", true); return; }
        if (Sprt.Active && now - lastValidBlock >= 12000)
        {
            // A long delivery gap invalidates the old baseline even if the PID stayed the same.
            StopReview("连续 12 秒无有效帧块", true);
            return;
        }
        if (review.Check(now, s, birth, out int at, out bool worse, out string evidence))
        {
            if (!s.ComparableFrames) evidence = "采样不足或读数失效，不作比较";
            if (worse && !Sprt.Active && s.ComparableFrames && !rebased && !sequentialDone)
            {
                RollBackBatch("VERIFY_T" + at, evidence, BrainAudit.Point(s), now);
                return;
            }
            audit.Add("VERIFY_T" + at, $"T+{at}s 分时复核", evidence, false,
                [rebased ? "调度内观察" : "同场景观测，不能证明因果"], reviewName, reviewCount, review.Before,
                s.ComparableFrames ? BrainAudit.Point(s) : null);
        }
        if (review.Done && !Sprt.Active) { review = null; batchStart = -1; }
    }

    internal void DrainSprtBlocks(ThermalStage currentStage)
    {
        if (bus == null) return;
        if (Sprt.Active && (bus.CurrentForegroundEpoch != Sprt.ForegroundEpoch || currentStage != Sprt.Stage ||
            leaseEpoch != Sprt.LeaseEpoch))
            StopReview(bus.CurrentForegroundEpoch != Sprt.ForegroundEpoch ? "前台窗口变化" :
                currentStage != Sprt.Stage ? "温控档位变化" : "调度批次变化", true);
        while (bus.TryDequeueFrameBlock(out var block))
        {
            if (!Sprt.Active) continue;
            int prior = Sprt.Blocks;
            var decision = Sprt.Step(in block, currentStage);
            if (Sprt.Blocks != prior) lastValidBlock = Environment.TickCount64;
            if (decision == SprtDecision.Pending) continue;
            if (decision == SprtDecision.Interrupted) { StopReview(Sprt.Interruption, true); continue; }
            string stats = $"blocks={Sprt.Blocks}/47 · Λ={Sprt.LogLambda:0.000}";
            if (decision == SprtDecision.Regressed)
            {
                RollBackBatch("SPRT_TRIP", stats, BlockPoint(), Environment.TickCount64);
                continue;
            }
            bool accepted = decision == SprtDecision.Accepted;
            audit.Add(accepted ? "SPRT_ACCEPT" : "SPRT_INCONC", accepted ? "序贯核验未见显著退化" : "SPRT 满 47 块未决",
                stats, false, [rebased ? "调度内观察" : "不代表调度提帧", "after.low 为有效块慢帧均值折算的 FPS"],
                Sprt.TargetExe, reviewCount, review?.Before, BlockPoint());
            Sprt.Reset();
            // Keep T+15/30 observations, without treating a single later spike as a new sequential verdict.
            sequentialDone = true;
        }
    }

    private void ResetPriorityEvidence(ProcessBook book)
    {
        if (priorityEvidence.Started)
            foreach (var row in book.All.Values) row.HighPrioritySinceMs = -1;
        priorityEvidence = default;
        priorityObserved = -1;
    }

    private void TickAntiHijack(Sample s, ProcessBook book, long now, BrainConfig config,
        in ContextIdentity context, bool eligible, HashSet<(int Pid, long Birth)>? sessionExempt)
    {
        if (!eligible || leases.Count != 0)
        {
            ResetPriorityEvidence(book);
            return;
        }
        bool continuous = priorityEvidence.Advance(s, context, now);
        priorityObserved = -1;
        foreach (var row in book.All.Values)
        {
            if (!continuous) row.HighPrioritySinceMs = -1;
            if (!(row.Cores >= .5) || row.Id == s.ForegroundPid || Excluded(row))
            { row.HighPrioritySinceMs = -1; continue; }
            if (JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.AntiHijack, book.Bus, sessionExempt)
                != MutationDisposition.Allowed)
            {
                row.HighPrioritySinceMs = -1;
                continue;
            }
            // Probe again before opening a run and at the final observation.
            if (row.HighPrioritySinceMs < 0 || now - row.LastPriorityProbeMs is < 0 or >= 2000 ||
                now - row.HighPrioritySinceMs >= 30000)
            {
                row.LastPriorityProbeMs = now;
                row.LastPriorityClass = 0;
                string p = row.ImagePath();
                if (p.Length > 0)
                {
                    var ok = JobNative.ReadCurrentQos(row.Id, row.Birth, p, out uint pri, out _, out _, out _, out _);
                    row.LastPriorityClass = (ok & JobChange.Priority) != 0 ? pri : 0;
                }
            }
            int rank = JobSafety.PriorityRank(row.LastPriorityClass);
            if (rank is not (3 or 4)) { row.HighPrioritySinceMs = -1; continue; } // Only AboveNormal (3) or High (4), never REALTIME (5)
            if (row.HighPrioritySinceMs < 0) row.HighPrioritySinceMs = now;
            priorityObserved = Math.Max(priorityObserved, (int)Math.Min(30000, now - row.HighPrioritySinceMs));
            if (now - row.HighPrioritySinceMs < 30_000) continue;

            uint targetPri = JobNative.Normal;
            var lease = new JobLease
            {
                Pid = row.Id,
                Birth = row.Birth,
                Path = row.ImagePath(),
                Name = row.Name,
                Kind = LeaseKind.AntiHijack,
                OwnedMask = JobChange.Priority,
                PendingMask = JobChange.Priority,
                OriginalPriority = row.LastPriorityClass,
                PreviousPriority = row.LastPriorityClass,
                IntendedPriority = targetPri,
                Start = now,
                LastBusy = now,
                PendingAcquisition = true
            };
            if (!lease.Valid()) continue;
            leases.Add(lease);
            if (!Save()) { leases.Remove(lease); break; }
            var res = bus != null && bus.CurrentForegroundEpoch != context.Epoch ? JobResult.Manual :
                JobNative.Apply(lease, s.ForegroundPid, requireNotForeground: true);
            lease.PendingAcquisition = false;
            int seconds = (int)((now - row.HighPrioritySinceMs) / 1000);
            ResetPriorityEvidence(book);
            if (res == JobResult.Ok)
            {
                if (!Save()) { lease.Releasing = true; Drain(); break; }
                activeEpoch = context.Epoch;
                priorityReview = default;
                priorityReview.Advance(s, context, now);
                playback.Arm(now);
                audit.Add("ANTI_HIJACK", "限制后台抢占", "暂时调回普通优先级", false,
                    [$"同一前台持续慢帧，后台高优先级持续 {seconds} 秒，当前占用 {row.Cores:0.0} 核"], row.Name, 1);
            }
            else if (lease.Applied != JobChange.None)
            {
                lease.OwnedMask = lease.Applied;
                lease.Releasing = true;
                Save();
                Drain();
            }
            else
            {
                leases.Remove(lease);
                Save();
            }
            break;
        }
    }

    private void TickSpillover(Sample sample, ProcessBook book, string[] whitelist,
        HashSet<(int Pid, long Birth)>? sessionExempt, ThermalStage stage, bool enabled, bool hasActivePacking, long now)
    {
        double ePct = sample.ECore, pPct = sample.PCore, phiStutter = sample.PhiStutter;
        if (eSets.Length == 0 || !hasActivePacking || bus == null || bus.CurrentForegroundEpoch != lastFgEpoch)
        {
            spilloverReadySince = -1;
            return;
        }
        bool canEnter = enabled && !spilloverActive && stage == ThermalStage.Normal && phiStutter == 0.0
            && now >= spilloverCooldownUntil && double.IsFinite(ePct) && ePct >= 85.0
            && double.IsFinite(pPct) && pPct < 40.0;
        if (!canEnter)
        {
            spilloverReadySince = -1;
            return;
        }
        if (spilloverReadySince < 0) { spilloverReadySince = now; return; }
        if (now - spilloverReadySince < 2000) return;

        if (!bus.Plane1Fast.TryRead(out var fast) || fast.Header.ForegroundEpoch != lastFgEpoch ||
            fast.Evidence != FrameEvidence.Valid || fast.IsLoadingScreen != 0 ||
            fast.Header.ForegroundPid != SceneClassifier.Foreground()) { spilloverReadySince = -1; return; }
        var spillSets = SelectSpillover(OsCapabilities.Current.Topology, fast, out var mask);
        if (spillSets.Length <= eSets.Length) { spilloverReadySince = -1; return; }
        bool anyOk = false, anyAttempted = false, anyUnresolved = false;
        foreach (var l in leases)
        {
            if (l.Releasing || (l.Kind & LeaseKind.Packing) == 0 || (l.OwnedMask & JobChange.CpuSets) == 0) continue;
            if (bus.CurrentForegroundEpoch != lastFgEpoch || SceneClassifier.Foreground() != fast.Header.ForegroundPid)
            { anyUnresolved = true; break; }
            if (!book.All.TryGetValue(l.Pid, out var row) || row.Birth != l.Birth ||
                JobSafety.CheckMutation(row, book, sample.ForegroundPid, whitelist, MutationPurpose.Spillover,
                    book.Bus, sessionExempt) != MutationDisposition.Allowed)
            {
                ReleaseByKind(LeaseKind.Packing, "核心分配前未通过活动与身份核验");
                return;
            }
            var res = JobNative.RetargetCpuSets(l, spillSets, () => Save(), out bool attemptedSet);
            if (res is JobResult.Manual or JobResult.Gone)
            {
                if (res == JobResult.Manual) manual[l.Pid] = l.Birth;
                ReleaseByKind(LeaseKind.Packing, "外部选择或目标身份已变化，停止调整核心");
                return;
            }
            if (attemptedSet) anyAttempted = true;
            if (res == JobResult.Ok) anyOk = true;
            else if (attemptedSet) anyUnresolved = true;
        }
        if (anyOk || anyAttempted)
        {
            borrowedMask = mask;
            spilloverActive = true;
            spilloverRetracting = anyUnresolved;
            spilloverReadySince = -1;
            BumpLeaseEpoch();
            StopReview("CPU 集合变化", true);
            if (!anyUnresolved)
                audit.Add("SPILLOVER_ENTER", "开启 E 核溢出", "按当前混合核心拓扑增加可用集合", false,
                    [$"U_E={ePct:0}% ≥85% · U_P={pPct:0}% <40% · Φ=0"]);
        }
    }

    private bool TransferablePriority(ProcessBook book)
    {
        // A special request cannot inherit learned CPU sets, a Job cap, a
        // fractional group or a transaction whose ownership is still unclear.
        if (sharedBatch || spilloverActive || Governor.Active || Pending || dirty) return false;
        double total = 0;
        foreach (var item in leases)
        {
            if ((item.Kind & LeaseKind.Packing) == 0) continue;
            if (item.PendingAcquisition || item.OwnedMask != JobChange.Priority ||
                !book.All.TryGetValue(item.Pid, out var row) || row.Birth != item.Birth ||
                !row.HasValidCpuDelta || !(row.Cores >= .35)) return false;
            total += row.Cores;
        }
        return WorkerBatches.AtFloor(total);
    }

    private void ChangeSource(in PackingSource next, ProcessBook book)
    {
        if (packingSource == next || Live.Packing == 0) return;
        switch (packingSource.To(next, !packingSource.Special && TransferablePriority(book)))
        {
            case PackingHandoff.Requalify:
                ReleaseByKind(LeaseKind.Packing, next.Special
                    ? "新请求不能沿用原调整，恢复后重新核验后台任务"
                    : "规则和温控均已解除，恢复后重新判断前台竞争");
                pressure = default;
                governorPressure = default;
                return;
            case PackingHandoff.EndComparison:
                Learning.EndAutomaticComparison();
                break;
        }
        packingSource = next;
        audit.Add("YIELD_SOURCE", "让路依据已变", "保持后台优先级，不延长原调整时限", false,
            [next.Description, "这段时间不计入自动让路效果"]);
    }

    internal bool CanTryMemory(long now) => authorityAcquired && !Blocked && !dirty && !rearm && review == null &&
        leases.Count == 0 && !Governor.Active && !Sprt.Active && !baselineWait.Waiting &&
        priorityObserved < 0 && now >= nextAcquire;

    internal bool Excluded(JobRecord row)
    {
        if (quarantine.Contains(row.Name) || manual.TryGetValue(row.Id, out long birth) && birth == row.Birth) return true;
        foreach (var l in leases) if (l.Pid == row.Id) return true;
        return false;
    }

    private static string Hints(JobChange flags)
    {
        var text = "临时降为低于正常优先级";
        if ((flags & JobChange.CpuSets) != 0) text += " · E 核默认集合";
        if ((flags & JobChange.Power) != 0) text += OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? " · EcoQoS" : " · LowQoS";
        if ((flags & JobChange.Memory) != 0) text += " · 低内存页优先级";
        if ((flags & JobChange.Io) != 0) text += " · 低 I/O 优先级 (1)";
        return text;
    }

    private string[] Evidence(Sample s, int count, string reason, JobChange flags) =>
    [
        reason, s.SceneReason,
        $"{(batches.Shared ? "同组编译任务" : "同组后台计算")} {count} 个，合计 {batches.Load:0.0} 核",
        "已核对进程、用户和会话，排除前台关联与豁免程序",
        Hints(flags), Learning.Selection
    ];

    // Backward-compatible overload used by tests\brain\Batch.cs.
    internal void Tick(Sample s, ProcessBook book, long now, string[] whitelist, string reason, bool simulate, bool scan, bool paused) =>
        Tick(s, book, now, new BrainConfig { Whitelist = whitelist, DryRun = simulate }, reason, simulate, scan, paused,
            ThermalStage.Normal, 0, 0, book.All.TryGetValue(s.ForegroundPid, out var current) ? current.Birth : 0, null);

    internal void Tick(
        Sample s, ProcessBook book, long now, BrainConfig config, string reason,
        bool simulate, bool scan, bool paused,
        ThermalStage thermalStage, ulong fgEpoch, ulong fgSwapChain, long fgBirth,
        HashSet<(int Pid, long Birth)>? sessionExempt, bool custom = false, int presenter = 0)
    {
        s.EfficiencyCores = eSets.Length;
        State = "";
        if (scan || simulate || paused || reason.Length == 0) MaxUtilityRisk = 0;
        bool globalUnable = !book.Ready || s.Locked || Blocked;
        bool fgUnknown = !book.ForegroundKnown || s.InvalidContext ||
            (bus != null && (bus.CurrentForegroundEpoch != fgEpoch || fgBirth <= 0));
        if (globalUnable || fgUnknown || paused || simulate) governorPressure = default;
        if (globalUnable) pressure = default;
        bool unsafeContext = s.AudioGlitch || s.HardwareNoise || !book.ActivityCurrent || Learning.Invalid;
        bool interrupted = unsafeContext && Live.Packing > 0;
        InitialCompetition(s, config, now, paused, fgUnknown || globalUnable, reason.Length > 0, custom, thermalStage);
        bool secondaryBurst = playback.Observe(s, book, now, leases.Count != 0);
        if (globalUnable || simulate || paused || fgUnknown || unsafeContext) playback.Clear();
        bool noPacking = paused || reason.Length == 0 || fgUnknown || unsafeContext;
        var source = new PackingSource(custom, thermalStage != ThermalStage.Normal);
        long presenterBirth = presenter > 0 && book.All.TryGetValue(presenter, out var owner) ? owner.Birth : 0;
        var context = new ContextIdentity(s.ForegroundPid, fgBirth, fgEpoch, fgSwapChain, thermalStage,
            s.GameForeground, s.MediaForeground, presenter, presenterBirth);
        bool presenterKnown = presenter > 0 ? presenter == s.ForegroundPid || presenterBirth > 0 :
            bus == null || !s.ForegroundFrames;
        if (!noPacking && !custom && thermalStage == ThermalStage.Normal && !presenterKnown)
        {
            noPacking = true;
            Competition(s, "guarded", "呈帧进程的身份尚未核实");
        }
        bool prioritySignal = config.AntiHijack && !simulate && !globalUnable && !noPacking && presenterKnown &&
            PriorityRun.Signal(s, context);
        if (!prioritySignal || leases.Count != 0 || !priorityEvidence.SameSource(s, context))
            ResetPriorityEvidence(book);
        bool measurable = !simulate && !globalUnable && !noPacking && config.Learning && !Learning.SaveFailed &&
            !playback.Mixed && fgEpoch != 0 && fgSwapChain != 0 && fgBirth > 0 && presenterKnown;
        bool mayWait = measurable && !custom && thermalStage == ThermalStage.Normal && leases.Count == 0 &&
            !Pending && !dirty && !rearm && review == null && now >= nextAcquire && HighGameLoad(s) &&
            !LearningWindow.IsStuttering(s) && PermitBatch(s, 1, thermalStage, false);
        // A scan must explicitly renew the wait below. Every earlier return,
        // including a lost candidate or a changed policy, cancels it.
        var priorWait = baselineWait;
        if (scan || !mayWait || !baselineWait.Applies(context)) baselineWait = default;
        if (globalUnable || simulate)
        {
            if (leases.Count > 0 && (!Pending || now >= nextRetry || !leases.TrueForAll(static l => l.Releasing)))
            {
                Release(simulate ? "切换到仅模拟" : "离开可用会话、失去可靠快照或 WAL 锁定");
                nextRetry = now + 5000;
            }
            if (globalUnable)
            {
                if (dirty && now >= nextRetry) { Save(); nextRetry = now + 5000; }
                batches.Clear();
                previewed = 0;
                State = Blocked ? (Journal.SchemaUnknown ? "恢复记录版本未知，停用调度" : "恢复记录异常，停用调度") : "";
                s.Leases = Count;
                return;
            }
        }
        else
        {
            authorityAcquired = true;
            if (paused)
            {
                // Pause releases all non-thermal process leases (L5 thermal remains independent).
                ReleaseByKind(LeaseKind.Packing | LeaseKind.AntiHijack | LeaseKind.MemoryShield | LeaseKind.QosHeal,
                    "用户暂停让路");
                batches.Clear();
                previewed = 0;
                State = "让路已暂停";
            }
            else if (fgUnknown || unsafeContext)
            {
                ReleaseByKind(LeaseKind.Packing | LeaseKind.AntiHijack | LeaseKind.QosHeal, "前台或活动来源暂不可识别，撤回算力让路");
                batches.Clear();
                previewed = 0;
            }
            else if (noPacking)
            {
                ReleaseByKind(LeaseKind.Packing, "离开适用打包场景");
                batches.Clear();
                previewed = 0;
            }
            if (fgUnknown && s.InvalidContext) ReleaseByKind(LeaseKind.MemoryShield, "前台身份变化，暂缓内存调整");
            if (!config.MemoryShield) ReleaseByKind(LeaseKind.MemoryShield, "关闭内存保护开关");
            if (!config.QosHealer) ReleaseByKind(LeaseKind.QosHeal, "关闭前台优先级修复");
            // A player can start AFTER the game has already acquired an E-core trial. There
            // is no pre-intervention video baseline in that case. End any strong trial before
            // re-evaluating the mixed workload, even if no new slow frames have been measured.
            if ((!config.Learning || !s.GameForeground || playback.Mixed || s.MediaPlayback || s.MediaForeground) &&
                leases.Exists(static l => !l.Releasing && (l.Kind & LeaseKind.Packing) != 0 &&
                    (l.OwnedMask & JobChange.CpuSets) != 0))
            {
                ReleaseByKind(LeaseKind.Packing, !config.Learning ? "已关闭学习，撤回额外的核心限制" :
                    "已开始播放或退出前台游戏，撤回额外的核心限制");
                nextAcquire = Math.Max(nextAcquire, now + 8000);
            }
            if (Live.Anti > 0)
            {
                bool keep = prioritySignal && priorityReview.Retain(s, context, now, scan);
                if (keep && scan)
                    foreach (var l in leases)
                        if (!l.Releasing && (l.Kind & LeaseKind.AntiHijack) != 0 &&
                            (!book.All.TryGetValue(l.Pid, out var row) || row.Birth != l.Birth ||
                                !row.HasValidCpuDelta || !(row.Cores >= .5))) { keep = false; break; }
                if (!keep)
                {
                    ReleaseByKind(LeaseKind.AntiHijack, "抢占条件已改变、前台退化或达到 60 秒上限");
                    nextAcquire = Math.Max(nextAcquire, now + 5000);
                }
            }
        }
        if (!simulate && (secondaryBurst || interrupted || Learning.NeedsRollback(s, context, now) || unsafeContext && leases.Count > 0))
        {
            ReleaseByKind(LeaseKind.Packing | LeaseKind.AntiHijack, secondaryBurst
                ? "后台播放应用慢帧突增，撤回让路且不计入学习"
                : "前台环境变化或慢帧突增，先回退并冷却");
            nextAcquire = now + 30000;
        }
        // A manual override, exit or new media protection in this very sample invalidates the
        // result, including the last observation of a ten-second window. Check it before learning.
        int priorCount = leases.Count;
        if (!simulate && (scan || leases.Count > 0))
        {
            Watch(s, book, config.Whitelist, sessionExempt, now, scan);
            if (scan) ReviewTick(s, now, fgBirth, fgEpoch, fgSwapChain, thermalStage);
        }
        // A source change at T+10 must be seen before scoring, including on
        // a policy wakeup with a cached process snapshot.
        if (!simulate && !noPacking) ChangeSource(source, book);
        if (priorCount != leases.Count && BatchCount() == 0)
        {
            playback.Clear();
            Learning.Stop("受测任务或调度条件已改变");
            if (!leases.Exists(static l => !l.Releasing && (l.Kind & LeaseKind.AntiHijack) != 0))
            {
                activeEpoch = 0;
                priorityReview = default;
            }
        }
        var load = AdaptivePolicy.Load(leases, book);
        bool ordinary = !simulate && !noPacking && !source.Special && !Pending;
        if (!ordinary) lowDemand = default;
        bool quiet = scan && lowDemand.Update(load, now, ordinary);
        bool stable = !simulate && !paused && !fgUnknown && !unsafeContext && !playback.Mixed && !Governor.Active && !spilloverActive &&
            !quiet && !Pending && (!source.Special || load.Count == 0) &&
            load.Count == leases.Count && leases.Count == priorCount;
        bool unhelpful = Learning.Observe(s, context, load, now, stable);
        string unavailable = comparison.StopReason(s, now, ordinary && Live.Packing > 0, Learning.ComparisonLost);
        if (!simulate && load.Count > 0 && Learning.IsProtected(load.Key))
        {
            ReleaseByKind(LeaseKind.Packing, "复核效果不佳或目标已豁免，恢复默认设置");
            nextAcquire = now + 30000;
        }
        else if (quiet || unavailable.Length > 0)
        {
            // Lost comparability is not a failure label. Give just the affected
            // workers a break so a post-release rebound cannot cause flapping.
            foreach (var l in leases)
            {
                if (l.Releasing || l.PendingAcquisition || (l.Kind & LeaseKind.Packing) == 0 ||
                    !book.All.TryGetValue(l.Pid, out var worker) || worker.Birth != l.Birth) continue;
                (worker.RetryAfterRelease ??= new()).Start(fgEpoch, now, !quiet);
            }
            string cause = quiet ? "这组任务连续 4 秒合计不足 0.8 核" : unavailable;
            ReleaseByKind(LeaseKind.Packing, cause);
            lowDemand = default;
            load = default;
            nextAcquire = Math.Max(nextAcquire, now + 1000);
            Competition(s, "cooldown", cause + "，已请求恢复");
        }
        else if (!simulate && unhelpful && load.Count > 0 && !custom && thermalStage == ThermalStage.Normal)
        {
            ReleaseByKind(LeaseKind.Packing, "这次让路未见可靠改善，先恢复进程设置");
            nextAcquire = Math.Max(nextAcquire, now + 5000);
            Competition(s, "cooldown", "让路未见可靠改善，已请求恢复");
        }
        if (!scan)
        {
            if (baselineWait.Applies(context))
                Competition(s, "watching", "后台已符合条件，补采调整前的帧时间", baselineWait.Elapsed(now), BaselineWait.BudgetMs);
            else if (priorityObserved >= 0 && prioritySignal && leases.Count == 0)
                Competition(s, "watching", "核对同一后台进程是否持续高优先级抢占", priorityObserved, 30000);
            if (noPacking || !PermitBatch(s, 1, thermalStage, custom)) { pressure = default; batches.Clear(); }
            if (noPacking || !LearningWindow.IsStuttering(s)) governorPressure = default;
            s.Leases = Count;
            if (leases.Count > 0) s.Target = leases[0].Name;
            return;
        }
        expired.Clear();
        foreach (var p in manual)
            if (!book.All.TryGetValue(p.Key, out var value) || value.Birth != p.Value) expired.Add(p.Key);
        foreach (var id in expired) manual.Remove(id);
        s.Leases = Count;

        if (fgUnknown || paused || stableEpoch != fgEpoch || now - lastScanEpochTick > 3500 ||
            priorSimulation != simulate || now < lastScanEpochTick)
        {
            batches.Clear();
            pressure = default;
            calmSince = -1;
        }
        priorSimulation = simulate;
        lastScanEpochTick = now;
        stableEpoch = fgEpoch;
        bool sustained = pressure.Update(s, context, now, !noPacking && PermitBatch(s, 1, thermalStage, custom), custom);

        bool hasActivePacking = false;
        long leaseAge = 0;
        foreach (var l in leases)
            if (!l.Releasing && (l.Kind & LeaseKind.Packing) != 0) { hasActivePacking = true; leaseAge = now - l.Start; break; }
        if (!simulate && hasActivePacking && leaseAge >= 60000)
        {
            // A bounded release also creates an opportunity to measure the unmodified workload.
            ReleaseByKind(LeaseKind.Packing, "已持续调整 60 秒，恢复默认并重新观察");
            nextAcquire = now + 15000;
            hasActivePacking = false;
        }
        bool comparable = !noPacking && LearningWindow.HasTiming(s);
        bool strongActive = hasActivePacking && leases.Exists(static l =>
            !l.Releasing && (l.Kind & LeaseKind.Packing) != 0 && (l.OwnedMask & JobChange.CpuSets) != 0);
        if (!hasActivePacking)
        {
            ActiveRisk = 0;
            spilloverActive = spilloverRetracting = false;
            borrowedMask = 0;
        }
        bool cap = governorPressure.Update(s, context, now,
            ordinary && config.JobGovernor && config.AllowJobAssignment && config.Learning &&
            strongActive && comparable && !playback.Mixed && !spilloverActive && Learning.AllowGovernor(s, load));
        if (!simulate)
        {
            bool hot = config.Thermal && thermalStage != ThermalStage.Normal && s.CpuStamp > 0;
            bool calm = hasActivePacking && !hot && !custom && comparable &&
                s.PCore is >= 0 and < 55 && s.PhiStutter < .005;
            if (!calm) calmSince = -1;
            else if (calmSince < 0) calmSince = now;
            else if (now - calmSince >= 12000)
            {
                ReleaseByKind(LeaseKind.Packing, "连续 12 秒未见前台算力压力");
                hasActivePacking = false;
                nextAcquire = now + 10000;
                calmSince = -1;
            }
            if (!paused && !fgUnknown)
            {
                TickAntiHijack(s, book, now, config, context, prioritySignal && now >= nextAcquire, sessionExempt);
                bool lend = ordinary && config.Spillover && config.Learning && comparable && !playback.Mixed && strongActive && s.GameForeground;
                FastRetractSpillover(s.PCore, s.PhiStutter, fgEpoch, thermalStage, lend, now);
                TickSpillover(s, book, config.Whitelist, sessionExempt, thermalStage, lend && !Sprt.Active && !rearm,
                    hasActivePacking, now);
                if (cap && hasActivePacking && SceneClassifier.Foreground() == s.ForegroundPid)
                    foreach (var l in leases)
                        if (!l.Releasing && (l.Kind & LeaseKind.Packing) != 0 && (bus == null || bus.CurrentForegroundEpoch == fgEpoch)
                            && book.All.TryGetValue(l.Pid, out var row) && row.Birth == l.Birth &&
                            JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.JobGovernor, book.Bus, sessionExempt)
                                == MutationDisposition.Allowed)
                            Governor.TryAssign(l, s.ForegroundPid, fgEpoch);
            }
            DrainSprtBlocks(thermalStage);
            Governor.Step(cap && SceneClassifier.Foreground() == s.ForegroundPid && (bus == null || bus.CurrentForegroundEpoch == fgEpoch),
                s.PhiStutter, s.IsLoadingScreen, fgEpoch, hasActivePacking && !paused, leases);
        }

        if (noPacking || dirty || Pending || review != null || rearm || hasActivePacking || now < nextAcquire || leases.Count > 0) return;
        batches.Find(book, s, config.Whitelist, now, pressure, context, !custom && thermalStage == ThermalStage.Normal,
            sessionExempt, excludedCandidate);
        if (leases.Count > 0) s.Target = leases[0].Name;
        if (batches.Candidates.Count == 0)
        {
            previewed = 0;
            if (batches.HasLoad && pressure.RequiredMs > 0)
                Competition(s, "watching", pressure.RequiredMs == 2000 ?
                    "核对同一批后台任务是否持续占用 CPU" : "等待同一批任务下的第二段独立慢帧",
                    batches.CoveredMs, pressure.RequiredMs);
            else if (priorityObserved >= 0)
                Competition(s, "watching", "核对同一后台进程是否持续高优先级抢占", priorityObserved, 30000);
            else if (batches.Delayed)
                Competition(s, "cooldown", "上次让路未见改善，暂缓重试");
            else if (batches.RestReason.Length != 0)
                Competition(s, "cooldown", batches.RestReason);
            else if (batches.Oversized)
                Competition(s, "guarded", $"同组任务超过 {LeaseStore.Limit} 个，无法完整记录恢复信息");
            else if (batches.GuardReason.Length != 0)
                Competition(s, "guarded", batches.GuardReason);
            return;
        }
        MaxUtilityRisk = batches.Risk;
        if (!sustained ||
            !PermitBatch(s, MaxUtilityRisk, config.Thermal ? thermalStage : ThermalStage.Normal, custom))
        {
            State = "后台负载不足以调整优先级";
            Competition(s, "idle", State);
            return;
        }
        bool baseline = measurable && Learning.HasBaseline(s, context, now);
        var action = Learning.Select(s, batches.Candidates, batches.Load,
            baseline && !batches.Shared && eSets.Length > 0 && thermalStage == ThermalStage.Normal, custom, context, now);
        if (action == LearningAction.Observe) { State = Learning.Selection; Competition(s, "guarded", State); return; }
        if (mayWait && !baseline && priorWait.Hold(context, now))
        {
            baselineWait = priorWait;
            State = "后台已符合条件，补采调整前的帧时间";
            Competition(s, "watching", State, baselineWait.Elapsed(now), BaselineWait.BudgetMs);
            return;
        }
        bool softOnly = action == LearningAction.Yield;
        Competition(s, "ready", simulate ? "符合让路条件，仅模拟" : "核对进程的当前设置");
        if (simulate && previewed > 0 && previewName == s.Target && now - lastPreview < 30000) return;

        int prior = leases.Count, prepared = 0;
        JobChange common = JobChange.All;
        string name = "";
        foreach (var row in batches.Candidates)
        {
            if (prior + prepared >= LeaseStore.Limit) break;
            if (Excluded(row)) continue;
            JobLease? candidate = JobNative.Prepare(row, eSets, now, softOnly);
            if (candidate == null)
            {
                // Do not transfer this worker's contribution to a partial transaction.
                // The unaffected siblings can establish a new independent group.
                row.RetryPackingAfter = now + 30000;
                continue;
            }
            // CPU contention never authorizes reducing page priority. A strong action adds
            // eligible E sets and low I/O only. Energy policy stays under Windows control.
            candidate.OwnedMask &= JobChange.Priority | JobChange.CpuSets | JobChange.Io;
            candidate.PendingMask = candidate.OwnedMask;
            if (name.Length == 0) name = row.Name;
            common &= candidate.Flags;
            prepared++;
            if (!simulate) { candidate.PendingAcquisition = true; leases.Add(candidate); }
        }
        if (prepared == 0 || prepared != batches.Candidates.Count)
        {
            if (!simulate && prepared > 0) leases.RemoveRange(prior, prepared);
            State = "部分进程的权限、身份或设置未通过核验";
            Competition(s, "guarded", State);
            nextAcquire = now + 3000;
            return;
        }
        if (simulate)
        {
            previewed = prepared;
            previewName = name;
            lastPreview = now;
            audit.Add("YIELD_PREVIEW", "后台让路预演", "未修改系统", true, Evidence(s, prepared, reason, common), name, prepared, BrainAudit.Point(s));
            return;
        }
        if (!Save())
        {
            leases.RemoveRange(prior, prepared);
            nextAcquire = now + 15000;
            Competition(s, "guarded", "无法写入恢复记录，本轮未调整进程");
            audit.Add("WAL_WRITE", "跳过后台让路", "无法提交恢复记录", false, ["本次未修改进程"], name, prepared);
            return;
        }
        int acquired = 0;
        common = JobChange.All;
        for (int i = leases.Count - 1; i >= prior; i--)
        {
            var l = leases[i];
            var result = bus != null && bus.CurrentForegroundEpoch != fgEpoch ||
                !book.All.TryGetValue(l.Pid, out var row) || row.Birth != l.Birth ||
                JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.Packing, book.Bus, sessionExempt)
                    != MutationDisposition.Allowed
                ? JobResult.Manual : JobNative.Apply(l, s.ForegroundPid);
            l.PendingAcquisition = false;
            if (result == JobResult.Ok)
            {
                acquired++;
                common &= l.Flags;
                continue;
            }
            if (result == JobResult.Retry && book.All.TryGetValue(l.Pid, out var denied) && denied.Birth == l.Birth)
                denied.RetryPackingAfter = now + 30000;
            l.OwnedMask = l.Applied;
            if (l.OwnedMask == 0) leases.RemoveAt(i);
            else l.Releasing = true;
        }
        if (acquired > 0 && (acquired != prepared || (bus != null && bus.CurrentForegroundEpoch != fgEpoch)))
        {
            for (int i = prior; i < leases.Count; i++) leases[i].Releasing = true;
            acquired = 0;
        }
        if (acquired > 0)
        {
            lowDemand = default;
            BumpLeaseEpoch();
            long birth = book.All.TryGetValue(s.ForegroundPid, out var fg) ? fg.Birth : 0;
            ActiveRisk = MaxUtilityRisk;
            sharedBatch = batches.Shared;
            packingSource = source;
            activeEpoch = fgEpoch;
            playback.Arm(now);
            comparison.Arm(s, now);
            Learning.Acquired(action, s, context, AdaptivePolicy.Load(leases, book), now,
                regular: !source.Special, promote: !sharedBatch, measurable: measurable);
            batchStart = now;
            reviewName = name;
            BeginReview(now, s, birth, fgEpoch, fgSwapChain, thermalStage, false);
            audit.Add(softOnly ? "YIELD_SOFT" : "YIELD_ECORE", softOnly ? "后台临时降优先级" : "后台使用能效核", "已写入并逐项核验", false,
                Evidence(s, acquired, reason, common), name, acquired, review?.Before);
        }
        if (acquired != prepared)
        {
            nextAcquire = now + 5000;
            Competition(s, "guarded", "进程身份、权限或写入结果未通过核验，本轮已中止");
            audit.Add("YIELD_ABORT", "申请未完成", "中止未核验的进程调整", false, ["前台切换、身份改变、权限或读回不一致"], name, prepared - acquired);
        }
        if (Pending) Drain();
        if (!Save())
        {
            Release("更新恢复记录失败");
            nextAcquire = now + 15000;
        }
        s.Leases = Count;
    }

    public void Dispose()
    {
        try { Governor.Dispose(); }
        finally { Learning.Dispose(); }
    }
}
