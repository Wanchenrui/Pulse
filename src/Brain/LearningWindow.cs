#nullable enable
using System;
using System.Diagnostics;

namespace Pulse;

internal readonly record struct ContextIdentity(int Pid, long Birth, ulong Epoch, ulong Chain,
    ThermalStage Stage, bool Game, bool Media, int Presenter = 0, long PresenterBirth = 0);

internal readonly record struct CandidateLoad(Guid Key, double Cores, int Count, ulong Signature)
{
    internal bool Similar(in CandidateLoad other) => Key == other.Key && Count == other.Count &&
        Signature == other.Signature && other.Cores >= Math.Max(.2, Cores * .55) && other.Cores <= Cores * 1.8;
}

internal readonly record struct WindowResult(LearningAction Action, DecisionContext Features,
    Guid Key, double BeforeMs, double AfterMs, double Reward, double Weight, double MeanCoreLoss, double NetChange);

// Present statistics cover the previous 3 seconds. Bound the capture by the fast
// sampler's own timestamps, since two equally spaced policy ticks can read samples
// with different ages. Replays without that clock include the 600 ms age allowance.
internal readonly record struct FrameStamp(long ObservedMs, long Start, long Published, double Fps, double P50)
{
    internal static FrameStamp None => new(-1, 0, 0, 0, 0);
    internal FrameStamp(Sample s, long now) : this(now, s.FrameSampleQpc, s.FramePublishQpc, s.Fps, s.P50) { }
    internal bool Valid => Start == 0 && Published == 0 || Start > 0 && Published >= Start;
    internal static bool FreshAt(Sample s, long policyQpc) => s.FrameSampleQpc > 0 &&
        s.FramePublishQpc >= s.FrameSampleQpc && s.FramePublishQpc <= policyQpc &&
        policyQpc - s.FrameSampleQpc <= Stopwatch.Frequency * 6 / 10;
    internal bool Follows(in FrameStamp prior) => ObservedMs - prior.ObservedMs is >= 500 and <= 1800 &&
        (Start == 0 && prior.Start == 0 || prior.Start > 0 && Start > prior.Published);
    internal bool Disjoint(in FrameStamp first) => Start > 0 && first.Published > 0
        ? Start - first.Published >= 3 * Stopwatch.Frequency
        : Start == 0 && first.Published == 0 && ObservedMs - first.ObservedMs >= 3600;
    internal bool CadenceChanged(Sample s) => s.MediaForeground
        ? Math.Abs(s.Fps / Fps - 1) > .30 || Math.Abs(s.P50 / P50 - 1) > .30
        : HybridJobScheduler.PossibleCap(Fps, s.Fps, s.P50, s.P95);
}

/// <summary>
/// Compare a short robust baseline with fully post-intervention captures over ten seconds.
/// Overlapping 1 Hz snapshots yield one observation per complete interval.
/// The first two seconds are migration transients.
/// The hard safety check is deliberately independent of whether a reward is usable.
/// </summary>
internal sealed class LearningWindow
{
    private readonly double[] before = new double[5], after = new double[18];
    private readonly FrameStamp[] captures = new FrameStamp[5], laterCaptures = new FrameStamp[18];
    private int head, count, used;
    private long started, lastLoadScan;
    private long cadenceSince = -1;
    private FrameStamp prior = FrameStamp.None, reference;
    private double median, purity, baselineRate, otherWorkers, baselineGpu;
    private double beforeMin, beforeMax, coreLossMs;
    private double earlyLow, earlyHigh;
    private ContextIdentity identity;
    private CandidateLoad target;
    private DecisionContext features;
    private LearningAction action;
    private bool comparing;
    private bool priorSpike, referenceSpike, recheckPacing;
    internal bool Evaluating => comparing && action != LearningAction.Observe;
    internal string Rejection { get; private set; } = "";

    internal static bool HasTiming(Sample s) => !s.MediaForeground ? s.ComparableFrames :
        !s.Locked && !s.InvalidContext && !s.IsLoadingScreen && !s.FrameTimingExpired && s.ForegroundFrames &&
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

    // A single interval can be present in every snapshot whose three-second
    // capture contains it. Remove each maximal such block in turn and recompute
    // the median. A calm noisy endpoint is then only one of the surviving readings.
    // The first and last captures are known to be disjoint, so a survivor exists.
    private static (double Low, double High) WithoutOneEvent(double[] values, FrameStamp[] times,
        int start, int length, double center)
    {
        Span<double> remaining = stackalloc double[length];
        double low = center, high = center;
        int previousEnd = 0;
        for (int left = 0; left < length; left++)
        {
            var first = times[(start + left) % times.Length];
            int right = left + 1;
            while (right < length && !times[(start + right) % times.Length].Disjoint(first)) right++;
            if (right <= previousEnd) continue;
            previousEnd = right;
            int n = 0;
            for (int i = 0; i < length; i++)
                if (i < left || i >= right) remaining[n++] = values[(start + i) % values.Length];
            if (n == 0) return (0, double.PositiveInfinity);
            double estimate = Median(remaining[..n]);
            low = Math.Min(low, estimate);
            high = Math.Max(high, estimate);
        }
        return (low, high);
    }

    // The apparent change may already have started before the intervention.
    // Preserve the time order around the ring, including for a natural window
    // whose baseline continues to advance. A lone endpoint cannot open a split.
    private (double Low, double High) EarlierChange(int oldest)
    {
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        for (int split = 2; split <= count - 2; split++)
        {
            double firstMin = double.PositiveInfinity, firstMax = double.NegativeInfinity;
            double lastMin = double.PositiveInfinity, lastMax = double.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                double value = before[(oldest + i) % before.Length];
                if (i < split)
                {
                    firstMin = Math.Min(firstMin, value);
                    firstMax = Math.Max(firstMax, value);
                }
                else
                {
                    lastMin = Math.Min(lastMin, value);
                    lastMax = Math.Max(lastMax, value);
                }
            }
            // The late readings must all be on the same side of every early
            // reading. Save the furthest point reached in that direction.
            if (firstMin > lastMax) low = Math.Min(low, lastMin);
            else if (firstMax < lastMin) high = Math.Max(high, lastMax);
        }
        return (low, high);
    }

    internal void Reset(string reason)
    {
        count = head = used = 0;
        comparing = false;
        priorSpike = referenceSpike = recheckPacing = false;
        cadenceSince = -1;
        prior = FrameStamp.None;
        Rejection = reason;
    }

    private bool Skip(LearningAction requested, string reason)
    {
        // When no hint was issued the latest readings still belong in the rolling
        // baseline. A failed intervention baseline must discard the entire window.
        if (requested == LearningAction.Observe) Rejection = reason;
        else Reset(reason);
        return false;
    }

    private string Baseline(Sample s, in ContextIdentity id, long now, out int oldest, out double center, out double quality)
    {
        center = quality = 0;
        oldest = (head + before.Length - count) % before.Length;
        if (count < 3 || id != identity || prior.ObservedMs != now || !prior.Disjoint(captures[oldest]) ||
            captures[oldest].CadenceChanged(s)) return "调整前的独立帧样本不足";
        center = Median(before.AsSpan(0, count));
        quality = Stability(before.AsSpan(0, count), center);
        // Three correlated readings of one long frame can dominate a five-point
        // median with zero MAD. Both independent ends must agree with that median.
        static bool Outlier(double value, double middle) =>
            Math.Abs(value - middle) > Math.Max(5, .45 * Math.Min(value, middle));
        return quality < .25 || Outlier(before[oldest], center) || Outlier(before[(head + before.Length - 1) % before.Length], center)
            ? "调整前帧时间波动过大" : "";
    }

    internal bool HasBaseline(Sample s, in ContextIdentity id, long now) =>
        Baseline(s, id, now, out _, out _, out _).Length == 0;

    // Calling Begin only after a successful, read-back verified acquisition prevents simulated
    // or half-completed hints from entering the intervention model.
    internal bool Begin(LearningAction requested, Sample s, in ContextIdentity id, in CandidateLoad load, long now)
    {
        if (requested != LearningAction.Observe &&
            (load.Key == Guid.Empty || load.Count <= 0 || !double.IsFinite(load.Cores) || load.Cores < .3 ||
                s.ProcessScanStamp > 0 && s.ProcessScanStamp != now))
            return Skip(requested, "调整前的任务负载不可核验");
        string reason = Baseline(s, id, now, out int oldest, out median, out purity);
        if (reason.Length != 0) return Skip(requested, reason);
        // Freeze the support bounds before the natural rolling buffer advances.
        (beforeMin, beforeMax) = WithoutOneEvent(before, captures, oldest, count, median);
        (earlyLow, earlyHigh) = EarlierChange(oldest);
        coreLossMs = 0;
        baselineGpu = s.Gpu;
        target = load;
        features = DecisionContext.From(s, requested == LearningAction.Observe ? s.WorkerCores : load.Cores);
        action = requested;
        reference = prior;
        referenceSpike = priorSpike;
        recheckPacing = false;
        cadenceSince = -1;
        baselineRate = s.Down;
        otherWorkers = Math.Max(0, s.WorkerCores - load.Cores);
        comparing = true;
        lastLoadScan = started = now;
        used = 0;
        Rejection = "";
        return true;
    }

    // FPS covers about 1.15 s. A single long frame leaving that interval can
    // look like a higher frame cap while the three-second median barely moves.
    // This exception never applies to admission, falling FPS, or media. The
    // scheduler's comparison guard always checks the original, unmodified test.
    private bool PossibleRecovery(in FrameStamp previous, bool spike, Sample s)
    {
        if (!Evaluating || !s.GameForeground || s.MediaForeground || !spike ||
            !(s.Fps > previous.Fps && previous.P50 > 0 && s.P50 >= .90 * previous.P50)) return false;
        recheckPacing = true;
        return true;
    }

    private static double TypicalInterval(ReadOnlySpan<FrameStamp> readings)
    {
        Span<double> values = stackalloc double[readings.Length];
        for (int i = 0; i < readings.Length; i++)
        {
            double ms = readings[i].P50;
            if (!double.IsFinite(ms) || ms <= 0) return double.NaN;
            values[i] = ms;
        }
        return Median(values);
    }

    internal static string ChangedWorkload(Sample s, in FrameStamp reference, double baselineGpu, double baselineRate,
        bool pendingRecovery = false)
    {
        if (double.IsFinite(baselineGpu) && double.IsFinite(s.Gpu) && Math.Abs(s.Gpu - baselineGpu) > 25)
            return "GPU 负载突变";
        if (!pendingRecovery && (HybridJobScheduler.PossibleCap(reference.Fps, s.Fps, s.P50, s.P95) || reference.CadenceChanged(s)) ||
            s.MediaForeground && baselineRate > 256 && (s.Down < baselineRate * .1 || s.Down > baselineRate * 4))
            return "帧率上限、码率或播放状态变化";
        return "";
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
        var stamp = new FrameStamp(s, now);
        if (!stamp.Valid) { Reset("帧采样时间无效"); return false; }
        if (prior.ObservedMs >= 0 && (identity != id || !stamp.Follows(prior)))
            Reset("前台、帧源、温控或采样周期变化");
        // FPS covers a shorter interval than P50. Check both before adding to the
        // baseline as well as during a comparison, including the acquisition tick.
        if (prior.ObservedMs >= 0 && prior.CadenceChanged(s) && !PossibleRecovery(prior, priorSpike, s))
            Reset("帧率变化，重新采集基线");
        identity = id;
        prior = stamp;
        priorSpike = s.Spikes > 0;
        if (!Evaluating && load.Count != 0) { Reset("干预中，不把结果记作自然波动"); return false; }
        if (!Evaluating)
        {
            before[head] = value;
            captures[head] = stamp;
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
        // Even if the final scoring tick coincides with the three-second stop,
        // no provisional observation may train the model before withdrawal.
        bool pendingRecovery = reference.CadenceChanged(s) && PossibleRecovery(reference, referenceSpike, s);
        if (!pendingRecovery) cadenceSince = -1;
        else if (cadenceSince < 0) cadenceSince = now;
        else if (now - cadenceSince >= 3000)
        { Reset("帧率变化已持续 3 秒，这段不计分"); return false; }
        string change = ChangedWorkload(s, reference, baselineGpu, baselineRate, pendingRecovery);
        if (change.Length > 0) { Reset(change); return false; }
        long age = now - started;
        // CPU deltas describe the preceding scan interval, not a point reading.
        // A policy wakeup can reuse the previous scan. Charge each interval
        // just once, at its actual length, and never finish on cached load.
        if (Evaluating)
        {
            long scan = s.ProcessScanStamp == 0 ? now : s.ProcessScanStamp;
            if (scan < lastLoadScan || scan > now || now - scan > 1800 || scan - lastLoadScan > 3500)
            { Reset("进程采样中断，跳过这次比较"); return false; }
            if (scan > lastLoadScan)
            {
                coreLossMs += Math.Clamp(1 - load.Cores / target.Cores, 0, .45) *
                    Math.Max(0, scan - Math.Max(started + 2000, lastLoadScan));
                lastLoadScan = scan;
            }
        }
        if (age <= 2000) return false;
        if (age > 11799 || used >= after.Length) { Reset("样本不连续"); return false; }
        // The three-second frame statistics can be 600 ms old at the policy tick.
        // Reject all captures that may still contain a pre-change frame.
        if (age < 3600 || !stamp.Disjoint(reference)) return false;
        laterCaptures[used] = stamp;
        after[used++] = value;
        if (age < 10000 || Evaluating && lastLoadScan != now) return false;
        if (used < 6 || !stamp.Disjoint(laterCaptures[0])) { Reset("调整后独立帧样本不足"); return false; }
        double observed = Median(after.AsSpan(0, used));
        double weight = purity * Stability(after.AsSpan(0, used), observed);
        if (weight < .20) { Reset("帧时间噪声过大"); return false; }
        // A single event cannot affect both periods. Bound the shift by removing
        // one possible disturbance from either side, not simultaneously from both.
        var (afterMin, afterMax) = WithoutOneEvent(after, laterCaptures, 0, used, observed);
        double supported = observed < median
            ? Math.Max(0, Math.Min(beforeMin - observed, median - afterMax))
            : Math.Min(0, Math.Max(beforeMax - observed, median - afterMin));
        // If one disturbance can explain more of an actionable change than all
        // unaffected readings together, one noisy survivor cannot prove a gain.
        // Apply the same test before blaming a worker for an apparent regression.
        double shift = Math.Abs(observed - median);
        if (shift > .04 * median && Math.Abs(supported) * 2 < shift)
        { Reset("一次波动就能解释大半变化，跳过这段比较"); return false; }
        // A separated pre-period suffix already reached or passed the range
        // of plausible later medians. Neither credit nor blame the adjustment.
        if (shift > .04 * median && (observed < median ? earlyLow <= afterMax : earlyHigh >= afterMin))
        { Reset("调整前已出现同向变化，这段不计分"); return false; }
        if (recheckPacing)
        {
            // The pre-period ring stays frozen during an intervention. Do not
            // substitute a faster median for tail improvement or for CPU cost.
            double typicalChange = 1 - TypicalInterval(laterCaptures.AsSpan(0, used)) / TypicalInterval(captures.AsSpan(0, count));
            if (!double.IsFinite(typicalChange) || typicalChange >= .10 ||
                shift > .04 * median && (typicalChange * (median - observed) <= 0 || Math.Abs(typicalChange) <= .04))
            { Reset("帧率回升后，常见帧和慢帧的变化不足以互相印证"); return false; }
        }
        double meanLoss = coreLossMs / (age - 2000);
        double timeCost = meanLoss * .20;
        double margin = Evaluating ? action == LearningAction.Yield ? .01 : .02 : 0;
        double net = (median - observed) / median - timeCost - margin;
        // Pass two separate tests: the median clears the action margin, and an
        // improvement survives removal of any one disturbance. Both charge the
        // measured CPU-time loss. Do not also tax each noisy survivor as an action.
        double witnessed = supported / median - timeCost;
        double reward = Math.Clamp(median > observed ? Math.Min(net, witnessed) : witnessed - margin, -.5, .5);
        result = new(action, features, target.Key, median, observed, reward, weight, meanLoss, net);
        if (Evaluating) Reset("");
        else { comparing = false; used = 0; Rejection = ""; }
        return true;
    }
}
