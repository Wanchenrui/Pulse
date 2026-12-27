#nullable enable
using System.Diagnostics;

namespace Pulse;

internal static partial class Test
{
    // Each three-second sample has catch-up intervals after a slow frame to
    // preserve its total duration and the FPS in the most recent second.
    private static void MediaTrace(Sample sample, double longestMs, int second = 3, params int[] stalls)
        => MediaTraceAt(24, sample, longestMs, second, stalls);

    private static void MediaTraceAt(int fps, Sample sample, double longestMs, int second = 3, params int[] stalls)
    {
        double period = 1000d / fps;
        int span = Math.Max(5, (int)Math.Ceiling(longestMs / period));
        double[] intervals = new double[3 * fps];
        Array.Fill(intervals, period);
        if (stalls.Length == 0) stalls = [0];
        foreach (int stall in stalls)
        {
            int at = 7 + (stall - second + 3) * fps;
            if (at < 0 || at >= intervals.Length) continue;
            intervals[at] = longestMs;
            Array.Fill(intervals, (span * period - longestMs) / (span - 1), at + 1, span - 1);
        }
        Assert(intervals.Min() > 0 && Math.Abs(intervals.Sum() - 3000) < .001, "valid three-second timeline");
        sample.Fps = fps;
        sample.FrameCount = intervals.Length;
        PresentListener.PacingFromIntervals(intervals, intervals.Length, out sample.Spikes,
            out sample.P50, out sample.P95, out sample.P99, out sample.Low, out sample.PhiStutter, sample.Bins);
    }

    private static void PressureChecks()
    {
        var id = TestContext with { Game = false, Media = true };
        PressurePhases(id);
        static Sample Video(int t, params int[] stalls)
        {
            var s = Timing(t * 1000L);
            s.GameForeground = false;
            s.MediaForeground = s.MediaPlayback = true;
            MediaTrace(s, 180, t, stalls);
            s.FrameSampleQpc = t * Stopwatch.Frequency;
            s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 1000;
            return s;
        }
        foreach (bool recurring in new[] { false, true })
        {
            var gate = new SustainedPressure();
            var window = new LearningWindow();
            int started = 0, slow = 0, learned = 0;
            for (int t = 3; t <= 18; t++)
            {
                var s = recurring ? Video(t, 3, 5, 7) : Video(t, 3);
                long now = t * 1000L;
                bool eligible = HybridJobScheduler.PermitBatch(s, .7, ThermalStage.Normal, false);
                if (eligible) slow++;
                bool ready = gate.Update(s, id, now, eligible, false);
                if (window.Tick(s, id, started == 0 ? default : Heavy, now, true, out var r)
                    && r.Action == LearningAction.Yield && r.Weight > .9 && r.Reward > .04) learned++;
                if (ready && started == 0)
                {
                    started = t;
                    Assert(window.Begin(LearningAction.Yield, s, id, Heavy, now), "stable recurring pressure baseline");
                }
            }
            if (recurring)
                Check(started == 8 && learned == 1, "distinct slow-frame windows still allow one weighted comparison");
            else
                Check(slow == 3 && started == 0 && learned == 0, "one 180 ms stall reported three times cannot earn intervention credit");
        }

        var contaminated = new LearningWindow();
        for (int t = 3; t <= 7; t++)
            contaminated.Tick(Video(t, 3), id, default, t * 1000, true, out _);
        Check(!contaminated.Begin(LearningAction.Yield, Video(7, 3), id, Heavy, 7000),
            "one stall cannot dominate a five-point baseline even if a separate rule issues a hint");

        var delayed = new SlowFrameRun();
        bool Delayed(int t, int lag)
        {
            var s = Video(t, 2, 4, 6);
            long now = t * 1000L + (t >= 6 ? 200 : 0);
            s.FrameSampleQpc = (now - lag) * Stopwatch.Frequency / 1000;
            s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 1000;
            return delayed.Update(s, id, now, true);
        }
        Check(!Delayed(3, 0) && !Delayed(4, 0) && !Delayed(5, 0) && !Delayed(6, 600) && Delayed(7, 600),
            "600 ms sampling lag keeps 3.2 seconds of wall time from being counted as independent frame windows");

        foreach (string change in new[] { "FPS", "P50", "gradual FPS", "gradual P50", "gap", "missing",
            "duplicate", "clock reset", "incomplete timestamp", "presenter", "chain" })
        {
            var window = new LearningWindow();
            var gate = new SustainedPressure();
            bool allowed = false;
            var source = id;
            for (int t = 3; t <= 7; t++)
            {
                var s = Video(t, 2, 4, 6);
                if (change == "gradual FPS") s.Fps *= Math.Pow(1.20, t - 3);
                if (change == "gradual P50") s.P50 *= Math.Pow(.80, t - 3);
                if (t == 7)
                {
                    switch (change)
                    {
                        case "FPS": s.Fps = 60; break;
                        case "P50": s.P50 = 1000d / 60; break;
                        case "gap": s.ActivityStamp += 1000; break;
                        case "missing": s.Evidence = FrameEvidence.DeliveryDelayed; break;
                        case "duplicate": s.FrameSampleQpc = 6 * Stopwatch.Frequency; break;
                        case "clock reset": s.FrameSampleQpc = Stopwatch.Frequency; break;
                        case "incomplete timestamp": s.FramePublishQpc = 0; break;
                        case "presenter": source = id with { PresenterBirth = 100101 }; break;
                        case "chain": source = id with { Chain = 999 }; break;
                    }
                }
                window.Tick(s, source, default, s.ActivityStamp, true, out _);
                bool eligible = HybridJobScheduler.PermitBatch(s, .7, ThermalStage.Normal, false);
                allowed |= gate.Update(s, source, s.ActivityStamp, eligible, false);
                if (t == 7)
                    Check(!allowed && !window.Begin(LearningAction.Yield, s, source, Heavy, s.ActivityStamp),
                        "pressure and baseline reject discontinuity: " + change);
            }
        }

        foreach (var (before, after) in new[] { (24, 60), (60, 24) })
        {
            var window = new LearningWindow();
            bool trained = false;
            for (int t = 3; t <= 17; t++)
            {
                var s = Video(t, 2, 4, 6);
                s.Fps = t < 9 ? before : after;
                s.P50 = 1000 / s.Fps;
                trained |= window.Tick(s, id, t <= 7 ? default : Heavy, t * 1000, true, out _);
                if (t == 7)
                    Assert(window.Begin(LearningAction.Yield, s, id, Heavy, 7000), "initial media cadence is stable");
            }
            Check(!trained && !window.Evaluating, $"playback rate {before} to {after} during comparison cannot earn credit");
        }
        foreach (string reason in new[] { "rule", "temperature", "steady high game load" })
        {
            var gate = new SustainedPressure();
            var key = reason == "temperature" ? id with { Stage = ThermalStage.Mild } : reason == "rule" ? id : TestContext;
            bool Ready(int t)
            {
                var s = Video(t, 2);
                if (key.Game) { s = Timing(t * 1000); s.PhiStutter = 0; }
                bool rule = reason == "rule";
                return gate.Update(s, key, t * 1000L, HybridJobScheduler.PermitBatch(s, .7, key.Stage, rule), rule);
            }
            Check(!Ready(3) && !Ready(4) && Ready(5), "unchanged two-second hold: " + reason);
        }
        var high = new SustainedPressure();
        bool Game(int t, bool busy, bool stutter)
        {
            var s = Timing(t * 1000);
            s.PhiStutter = stutter ? .08 : 0;
            s.PCore = busy ? 76 : 35;
            return high.Update(s, TestContext, s.ActivityStamp, HybridJobScheduler.PermitBatch(s, .7, ThermalStage.Normal, false), false);
        }
        Check(!Game(1, false, true) && !Game(2, false, true) && !Game(3, true, false) &&
            !Game(4, true, false) && Game(5, true, false),
            "an isolated low-load stall cannot pre-qualify a newly busy game");
        high = default;
        Check(!Game(1, true, true) && !Game(2, true, true) && Game(3, true, false),
            "two seconds of independent high game load survive a brief overlapping stall");
        Check(LearningWindow.Severe(42, Video(4, 3)), "the first severe stall still permits immediate rollback");
    }

    // Jitter the alignment independently of the frame signal. Feed a slow reading
    // only while the full 180 ms interval is inside the 3-second capture. For each
    // trace, compare that one-off event to continuous pressure at identical times.
    private static void PressurePhases(ContextIdentity id)
    {
        const int trials = 10000;
        var random = new Random(1729);
        foreach (int fps in new[] { 24, 30 })
        {
            Sample Trace(double longest)
            {
                var s = Timing(0);
                s.GameForeground = false;
                s.MediaForeground = s.MediaPlayback = true;
                MediaTraceAt(fps, s, longest);
                return s;
            }
            var slow = Trace(180);
            var smooth = Trace(1000d / fps);
            bool Eligible(Sample s) => HybridJobScheduler.PermitBatch(s, .7, ThermalStage.Normal, false);
            Assert(Eligible(slow) && !Eligible(smooth), "trace reaches the slow-frame gate");
            int prior = 0, triggered = 0, sustained = 0, observed = 0, spurious = 0;
            for (int i = 0; i < trials; i++)
            {
                int now = 1200, first = -1, start = random.Next(3000, 4701);
                var once = new SustainedPressure();
                var recurring = new SustainedPressure();
                var window = new LearningWindow();
                bool old = false, acted = false, repeated = false;
                for (int tick = 0; tick < 23; tick++)
                {
                    now += random.Next(870, 1170);
                    int capture = now - random.Next(601);
                    var s = capture >= start + 180 && capture - start <= 3000 ? slow : smooth;
                    s.ActivityStamp = slow.ActivityStamp = now;
                    s.FrameSampleQpc = slow.FrameSampleQpc = capture * Stopwatch.Frequency / 1000;
                    s.FramePublishQpc = slow.FramePublishQpc =
                        s.FrameSampleQpc + random.Next(1, 501) * Stopwatch.Frequency / 1000000;
                    bool eligible = Eligible(s);
                    if (!eligible) first = -1;
                    else if (first < 0) first = now;
                    old |= first >= 0 && now - first >= 2000;
                    acted |= once.Update(s, id, now, eligible, false);
                    repeated |= recurring.Update(slow, id, now, true, false);
                    if (window.Tick(s, id, default, now, true, out var result))
                    {
                        observed++;
                        if (result.Reward > .04) spurious++;
                    }
                }
                if (old) prior++;
                if (acted) triggered++;
                if (repeated) sustained++;
            }
            Check(prior > 0 && triggered == 0 && sustained == trials && observed > 0 && spurious == 0,
                $"{fps} Hz, {trials} simulated traces, single stall through 2 s gate {prior}, new gate {triggered}, " +
                $"recurring through new gate {sustained}, spurious gains {spurious}/{observed}");
        }
    }
}
