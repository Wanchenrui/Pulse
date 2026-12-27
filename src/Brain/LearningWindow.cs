#nullable enable
using System;

namespace Pulse;

internal readonly record struct ContextIdentity(int Pid, long Birth, ulong Epoch, ulong Chain,
    ThermalStage Stage, bool Game, bool Media, int Presenter = 0, long PresenterBirth = 0);

internal readonly record struct CandidateLoad(Guid Key, double Cores, int Count, ulong Signature)
{
    internal bool Similar(in CandidateLoad other) => Key == other.Key && Count == other.Count &&
        Signature == other.Signature && other.Cores >= Math.Max(.2, Cores * .55) && other.Cores <= Cores * 1.8;
}

internal readonly record struct WindowResult(LearningAction Action, DecisionContext Features,
    Guid Key, double BeforeMs, double AfterMs, double Reward, double Weight);

/// <summary>
/// Compare a short robust baseline with the final eight seconds of a ten-second window.
/// The 1 Hz snapshots overlap: they yield ONE observation per complete window, never
/// eight independent reward samples. The first two seconds are migration transients.
/// The hard safety check is deliberately independent of whether a reward is usable.
/// </summary>
internal sealed class LearningWindow
{
    private readonly double[] before = new double[5], after = new double[10];
    private int head, count, used;
    private long prior = -1, started;
    private double median, purity, referenceFps, baselineRate, otherWorkers;
    private ContextIdentity identity;
    private CandidateLoad target;
    private DecisionContext features;
    private LearningAction action;
    private bool comparing;
    internal bool Evaluating => comparing && action != LearningAction.Observe;
    internal string Rejection { get; private set; } = "";

    internal static bool HasTiming(Sample s) => s.ComparableFrames ||
        s.MediaForeground && !s.Locked && !s.InvalidContext && !s.IsLoadingScreen && s.ForegroundFrames &&
        s.Evidence == FrameEvidence.Valid && s.FrameCount >= 40 && s.Fps is >= 18 and <= 360 &&
        s.P50 is > 0 and <= 80 && s.P99 >= s.P50 && s.P99 <= 1000 && double.IsFinite(s.PhiStutter);

    internal static bool IsStuttering(Sample s) =>
        HasTiming(s) && s.PhiStutter >= .02 && (!s.MediaForeground ||
            (s.P50 > 0 && s.P99 > Math.Max(1.65 * s.P50, s.P50 + 12)));

    internal static bool Confounded(Sample s) => s.HardwareNoise || s.AudioGlitch || s.Dpc >= 10 ||
        s.Remote || s.NvEnc >= 1 && s.EncodePids.Length == 0 ||
        s.Disk1Ms >= 35 && s.Disk1Queue >= 2 || s.Disk2Ms >= 35 && s.Disk2Queue >= 2 ||
        s.MediaForeground && (s.Loss >= 2 || s.ProxyLoss >= 2 || s.Jitter >= 70 || s.ProxyJitter >= 70);

    internal static double Tail(Sample s)
    {
        if (!HasTiming(s) || !double.IsFinite(s.P99) || s.P99 is <= 0 or > 1000) return double.NaN;
        // 24 fps over three seconds cannot provide the 100 intervals required by the 1% low.
        // Use P99 consistently for media; never substitute desktop refresh or zero for missing data.
        return s.MediaForeground ? s.P99 : .65 * s.P99 + .35 * 1000 / s.Low;
    }

    internal static bool Severe(double baselineMs, Sample s)
    {
        if (s.AudioGlitch) return true;
        double tail = Tail(s);
        return double.IsFinite(baselineMs) && baselineMs > 0 && double.IsFinite(tail)
            && tail > Math.Max(1.45 * baselineMs, baselineMs + 5) && s.PhiStutter > .02;
    }

    private static double Median(ReadOnlySpan<double> data)
    {
        Span<double> copy = stackalloc double[data.Length];
        data.CopyTo(copy);
        copy.Sort();
        int n = copy.Length;
        return (copy[(n - 1) / 2] + copy[n / 2]) * .5;
    }

    private static double Stability(ReadOnlySpan<double> data, double center)
    {
        Span<double> deviations = stackalloc double[data.Length];
        for (int i = 0; i < data.Length; i++) deviations[i] = Math.Abs(data[i] - center);
        double relative = 1.4826 * Median(deviations) / Math.Max(1, center);
        return Math.Clamp(1 - 3.5 * relative, 0, 1);
    }

    internal void Reset(string reason)
    {
        count = head = used = 0;
        comparing = false;
        prior = -1;
        Rejection = reason;
    }

    // Calling Begin only after a successful, read-back verified acquisition prevents simulated
    // or half-completed hints from entering the intervention model.
    internal bool Begin(LearningAction requested, Sample s, in ContextIdentity id, in CandidateLoad load, long now)
    {
        if (count < 3 || id != identity || prior != now || requested != LearningAction.Observe &&
            (load.Key == Guid.Empty || load.Count <= 0 || !double.IsFinite(load.Cores) || load.Cores < .3))
        { Reset("干预前稳定样本不足"); return false; }
        median = Median(before.AsSpan(0, count));
        purity = Stability(before.AsSpan(0, count), median);
        if (purity < .25) { Reset("干预前帧时间波动过大"); return false; }
        target = load;
        features = DecisionContext.From(s, requested == LearningAction.Observe ? s.WorkerCores : load.Cores);
        action = requested;
        referenceFps = s.Fps;
        baselineRate = s.Down;
        otherWorkers = Math.Max(0, s.WorkerCores - load.Cores);
        comparing = true;
        started = now;
        used = 0;
        Rejection = "";
        return true;
    }

    internal bool Tick(Sample s, in ContextIdentity id, in CandidateLoad load,
        long now, bool allow, out WindowResult result)
    {
        result = default;
        if (!allow) { Reset("当前只执行保护，不更新学习参数"); return false; }
        if (id.Birth <= 0 || id.Pid <= 0 || id.Epoch == 0 || id.Chain == 0 ||
            id.Presenter > 0 && id.Presenter != id.Pid && id.PresenterBirth <= 0 ||
            !s.ActivityFresh(now) || s.InvalidContext || s.Locked || s.IsLoadingScreen)
        { Reset("等待稳定的窗口和活动来源"); return false; }
        double value = Tail(s);
        if (!double.IsFinite(value) || !double.IsFinite(s.Fps) || s.Fps <= 0)
        { Reset("应用帧数据不足"); return false; }
        if (Confounded(s)) { Reset("外部干扰，跳过这段观测"); return false; }
        if (!double.IsFinite(s.WorkerCores) || s.WorkerCores < 0 || s.MediaForeground && !double.IsFinite(s.Down))
        { Reset("后台负载或播放网络读数不足"); return false; }
        if (prior >= 0 && (identity != id || now - prior is < 500 or > 1800))
            Reset("前台、帧源、温控或采样周期变化");
        identity = id;
        prior = now;
        if (!Evaluating && load.Count != 0) { Reset("干预中，不把结果记作自然波动"); return false; }
        if (!Evaluating)
        {
            before[head] = value;
            head = (head + 1) % before.Length;
            count = Math.Min(before.Length, count + 1);
        }
        if (!comparing)
        {
            if (count >= before.Length) Begin(LearningAction.Observe, s, id, default, now);
            return false;
        }
        if (Evaluating && !target.Similar(load))
        { Reset("目标退出、换批或负载突变"); return false; }
        if (Math.Abs(Math.Max(0, s.WorkerCores - load.Cores) - otherWorkers) > Math.Max(1, otherWorkers * .60))
        { Reset("其他后台负载发生突变"); return false; }
        if (HybridJobScheduler.PossibleCap(referenceFps, s.Fps, s.P50, s.P95) ||
            s.MediaForeground && (Math.Abs(s.Fps / referenceFps - 1) > .30 ||
                baselineRate > 256 && double.IsFinite(s.Down) && (s.Down < baselineRate * .1 || s.Down > baselineRate * 4)))
        { Reset("帧率上限、码率或播放状态变化"); return false; }
        long age = now - started;
        if (age <= 2000) return false;
        if (used < after.Length) after[used++] = value;
        if (age < 10000) return false;
        if (age > 11799 || used < 6) { Reset("样本不连续"); return false; }
        double observed = Median(after.AsSpan(0, used));
        double weight = purity * Stability(after.AsSpan(0, used), observed);
        if (weight < .20) { Reset("帧时间噪声过大"); return false; }
        double cost = Evaluating
            ? Math.Clamp(1 - load.Cores / target.Cores, 0, .45) * .20 + (action == LearningAction.Yield ? .01 : .02)
            : 0;
        double reward = Math.Clamp((median - observed) / median - cost, -.5, .5);
        result = new(action, features, target.Key, median, observed, reward, weight);
        if (Evaluating) Reset("");
        else { comparing = false; used = 0; Rejection = ""; }
        return true;
    }
}
