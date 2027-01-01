#nullable enable
using System.Diagnostics;

namespace Pulse;

internal static partial class Test
{
    private static JobRecord Compiler(int pid, long birth, double cores) => new(pid, birth, "cl.exe")
    {
        Cores = cores, HasValidCpuDelta = true, HardFaultsPerSec = 0
    };

    private static void CompetitionChecks(string folder)
    {
        SettlementChecks();
        TriggerChecks(folder);
        var idle = new IdleHold();
        Check(idle.Keep(false, true, 8, 0, 1000) && idle.Keep(true, true, 19, 0, 2000) &&
            idle.Keep(true, true, 7, 0, 3000) && idle.Keep(true, true, 8, .22, 4000) &&
            !idle.Keep(true, false, 8, 0, 5000), "a transient service/audio pulse preserves idle, input exits immediately");
        bool away = true;
        for (int i = 1; i <= 6; i++) away &= idle.Keep(true, true, 21, 0, i * 1000);
        Check(away && !idle.Keep(true, true, 21, 0, 7000) && !idle.Keep(false, true, 21, 0, 8000),
            "sustained background activity is visible after six seconds even without input");
        idle.Keep(true, true, 17, 0, 20000);
        Check(idle.Keep(true, true, 17, 0, 28000) && !idle.Keep(true, true, double.NaN, 0, 29000),
            "a time gap is not sustained activity and missing CPU data cannot establish quiet");
        static (int Transitions, string OnInput) Bursts(bool useHold)
        {
            var state = new SceneClassifier();
            var hold = new IdleHold();
            var sample = new Sample();
            int changes = 0;
            string prior = "";
            for (int t = 0; t <= 305; t++)
            {
                bool away = t < 305;
                double cpu = t > 0 && t % 10 == 0 ? 21 : 8;
                double peak = away && t % 10 == 5 ? .24 : 0;
                bool remain = useHold ? hold.Keep(prior == "Idle", away, cpu, peak, t * 1000) :
                    away && cpu < 15 && peak < .20;
                state.SetScene(sample, remain ? "Idle" : "Daily", "test", t * 1000, "", false);
                if (away && prior.Length > 0 && prior != sample.Scene) changes++;
                prior = sample.Scene;
            }
            return (changes, sample.Scene);
        }
        var legacy = Bursts(false);
        var held = Bursts(true);
        Check(legacy.Transitions == 120 && held.Transitions == 0 && legacy.OnInput == "Daily" && held.OnInput == "Daily",
            "60 isolated service and audio spikes, idle transitions 120 to 0 with same-tick exit on actual input");

        var game = Timing(1000);
        game.PhiStutter = 0;
        game.CpuTemp = double.NaN;
        game.CpuStamp = 0;
        Check(!ThermalPolicy.ValidPackage(game, 100000) && BrainEngine.ProcessCadence(game, double.NaN, false, true, false) == 850 &&
            BrainEngine.InitialAuthority(false, false, false, true) == AuthorityState.Active &&
            BrainEngine.InitialAuthority(false, false, false, false) == AuthorityState.Recovering &&
            BrainEngine.InitialAuthority(false, true, false, true) == AuthorityState.Observer &&
            BrainEngine.InitialAuthority(true, false, false, true) == AuthorityState.Observer &&
            BrainEngine.InitialAuthority(false, true, true, true) == AuthorityState.Blocked,
            "CPU policy can scan under missing temperature while observer and recovery protection take precedence");
        Check(!ProcessBook.ComparableCpu(0, 1, 10000000, 0, 9000000) &&
            !ProcessBook.ComparableCpu(1, 3, 10000000, 9000000, 19000000) &&
            !ProcessBook.ComparableCpu(2, 3, 10000000, 9000000, 2000) &&
            ProcessBook.ComparableCpu(2, 3, 10000000, 9000000, 18000000),
            "only consecutive same-instance scans with a monotonic CPU counter support a demand estimate");
        Check(JobSafety.AllowedImage(@"C:\Program Files\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.40\bin\Hostx64\x64\cl.exe") &&
            JobSafety.AllowedImage(@"E:\custom build\packages\runtime.win-x64.microsoft.dotnet.ilcompiler\8.0\tools\ilc.exe") &&
            !JobSafety.AllowedImage(Path.Combine(Environment.SystemDirectory, "cl.exe")) &&
            !JobSafety.AllowedImage(@"D:\SteamApps\common\game\cl.exe") &&
            !JobSafety.Compiler("dotnet.exe") && !JobSafety.Compiler("csc.dll"),
            "compiler location can vary while system, game and generic host protections still apply");
        long clock = Stopwatch.Frequency;
        game.FrameSampleQpc = clock;
        game.FramePublishQpc = clock + 1;
        Check(!FrameStamp.FreshAt(game, clock) && FrameStamp.FreshAt(game, clock + clock * 6 / 10) &&
            !FrameStamp.FreshAt(game, clock + clock * 6 / 10 + 1),
            "a newer bus sample cannot refresh a delayed policy copy or authorize a future publication");
        game.FrameTimingExpired = true;
        Check(!LearningWindow.HasTiming(game) && !HybridJobScheduler.PermitBatch(game, .82, ThermalStage.Normal, false) &&
            HybridJobScheduler.PermitBatch(game, .82, ThermalStage.Normal, true),
            "outdated frames fail automatic demand without suppressing an explicit non-frame rule");
        game.FrameSampleQpc = game.FramePublishQpc = 0;
        game.FrameTimingExpired = false;
        var id = TestContext;
        void Next(BatchEvidence proof, ref SustainedPressure gate, List<JobRecord> members, long now,
            bool allowShared = true, bool custom = false)
        {
            game.ActivityStamp = now;
            gate.Update(game, id, now, HybridJobScheduler.PermitBatch(game, 1, id.Stage, custom), custom);
            proof.Record(members, new FrameStamp(game, now), gate, allowShared);
        }

        var pressure = new SustainedPressure();
        var evidence = new BatchEvidence();
        var stable = Compiler(1101, 900, .9);
        for (int i = 1; i <= 8; i++)
            Next(evidence, ref pressure, [Compiler(1101, 900 + i, .95)], i * 1000);
        Check(pressure.Ready && !evidence.Ready && evidence.HasLoad && evidence.CoveredMs == 0,
            "same-parent same-path replacement, even with a reused PID, cannot inherit a prior target's CPU evidence");
        for (int i = 9; i <= 11; i++)
            Next(evidence, ref pressure, [stable, Compiler(1102, i + 100, 1.4)], i * 1000);
        Check(evidence.Ready && evidence.CoveredMs == 2000 && evidence.Qualified.Count == 1 && evidence.Qualified[0] == stable,
            "a stable candidate remains eligible but a freshly launched sibling is never bundled into that lease");
        for (int i = 12; i <= 18; i++)
        {
            stable.Cores = i % 2 == 0 ? .4 : .95;
            Next(evidence, ref pressure, [stable, Compiler(1103, i + 100, .6)], i * 1000);
        }
        Check(!evidence.Ready, "temporary siblings cannot fill a dip in the surviving cohort's occupied cores");

        bool Acceptance(List<JobRecord> workers, bool shared = true)
        {
            pressure = default;
            evidence = new BatchEvidence();
            for (int i = 1; i <= 3; i++)
                Next(evidence, ref pressure, workers, i * 1000, shared);
            return evidence.Ready;
        }
        var siblings = Enumerable.Range(1, 4).Select(i => Compiler(i, 100, .25)).ToList();
        Check(Acceptance(siblings) && evidence.Shared && evidence.Qualified.Count == 4 && !Acceptance(siblings, false),
            "four verified compiler leaves can jointly carry a core only in the ordinary shared route");
        Check(!Acceptance(siblings.Take(3).ToList()), "small compiler siblings still need 0.8 cores on every scan");
        Check(Acceptance(Enumerable.Range(1, 8).Select(i => Compiler(i, 100, .10)).ToList()) &&
            WorkerBatches.Rate(evidence, game, true).Score > .45 &&
            !WorkerBatches.AtFloor(.799999) && !WorkerBatches.AtFloor(double.NaN),
            "eight tenth-core leaves meet the floor exactly despite binary summation");
        foreach (double cores in new[] { .34, .35, .37, .72 })
        {
            var rows = Enumerable.Range(1, 3).Select(i => Compiler(i, 100, cores)).ToList();
            Check(Acceptance(rows) && WorkerBatches.Rate(evidence, game, true).Score >= .45 &&
                evidence.Shared == (cores < .4),
                "compiler eligibility stays monotone through the ordinary per-process threshold at " + cores);
        }
        pressure.Update(game, id, 4000, true, false); // No scan of background candidates at this tick.
        Next(evidence, ref pressure, evidence.Qualified.ToList(), 5000);
        Check(pressure.Ready && evidence.HasLoad && !evidence.Ready && evidence.CoveredMs == 0,
            "a skipped batch scan loses candidate time even while foreground demand continues");
        foreach (var restriction in new[] { "generic", "children", "visible", "recent", "audio", "faults", "missing-delta" })
        {
            var workers = Enumerable.Range(1, 4).Select(i => Compiler(i, 100, .25)).ToList();
            switch (restriction)
            {
                case "generic":
                    workers[0] = new JobRecord(1, 100, "python.exe") { Cores = .25, HasValidCpuDelta = true, HardFaultsPerSec = 0 };
                    break;
                case "children": workers[0].HasChildren = true; break;
                case "visible": workers[0].Visible = true; break;
                case "recent": workers[0].RecentFamily = true; break;
                case "audio": workers[0].MediaProtected = true; break;
                case "faults": workers[0].HardFaultsPerSec = 20; break;
                default: workers[0].HasValidCpuDelta = false; break;
            }
            Check(!Acceptance(workers), "sub-threshold grouping retains the gate for " + restriction);
        }
        stable.Cores = .95;
        game.PhiStutter = .05;
        pressure = default;
        evidence = new BatchEvidence();
        for (int i = 1; i <= 7; i++)
        {
            game.FrameSampleQpc = Stopwatch.Frequency * i;
            game.FramePublishQpc = game.FrameSampleQpc + Stopwatch.Frequency / 100;
            Next(evidence, ref pressure, i < 5 ? [] : [stable], i * 1000);
        }
        Check(pressure.Ready && !evidence.Ready && evidence.CoveredMs == 1990 && pressure.RequiredMs == 3000,
            "foreground-only slowdown before a worker appeared cannot be borrowed for its waiting time");
        for (int i = 8; i <= 9; i++)
        {
            game.FrameSampleQpc = Stopwatch.Frequency * i;
            game.FramePublishQpc = game.FrameSampleQpc + Stopwatch.Frequency / 100;
            Next(evidence, ref pressure, [stable], i * 1000);
        }
        Check(evidence.Ready && evidence.CoveredMs == 3000, "the same late worker qualifies once independently observed");
        id = TestContext with { Epoch = 11 };
        game.FrameSampleQpc = 10 * Stopwatch.Frequency;
        game.FramePublishQpc = game.FrameSampleQpc + 1;
        Next(evidence, ref pressure, [stable], 10000);
        Check(!evidence.Ready && evidence.CoveredMs == 0, "competition progress resets at foreground epoch change");
        Next(evidence, ref pressure, [stable], 11000, false, true);
        Check(!evidence.Ready && pressure.RequiredMs == 2000 && evidence.CoveredMs == 0,
            "an explicit rule must earn its own two seconds of joint evidence");

        Check(HybridJobScheduler.PossibleCap(120, 237, 1000d / 237, 4.31) &&
            HybridJobScheduler.PossibleCap(240, 113, 1000d / 113, 9.1) &&
            !HybridJobScheduler.PossibleCap(120, 237, 1000d / 237, 9.2),
            "bidirectional custom pacing changes are separated from irregular spikes");
        EffectChecks(folder);
    }

    private static void TriggerChecks(string folder)
    {
        var auto = new PackingSource(false, false);
        var rule = new PackingSource(true, false);
        var heat = new PackingSource(false, true);
        var both = new PackingSource(true, true);
        Check(auto.To(auto, false) == PackingHandoff.Continue &&
            heat.To(heat, true) == PackingHandoff.Continue && rule.To(rule, true) == PackingHandoff.Continue &&
            heat.To(both, false) == PackingHandoff.Continue && both.To(rule, false) == PackingHandoff.Continue &&
            rule.To(heat, false) == PackingHandoff.Continue && both.To(heat, true) == PackingHandoff.Continue,
            "overlapping heat and rule requests keep one existing priority adjustment and its original deadline");
        foreach (var special in new[] { rule, heat, both })
        {
            Check(auto.To(special, true) == PackingHandoff.EndComparison &&
                auto.To(special, false) == PackingHandoff.Requalify &&
                special.To(auto, true) == PackingHandoff.Requalify && special.To(auto, false) == PackingHandoff.Requalify,
                "only a verified ordinary priority hint can continue into a special request, and never back into automatic control");
        }

        string directory = Path.Combine(folder, "source-change");
        Directory.CreateDirectory(directory);
        using var audit = new BrainAudit(directory);
        using var policy = new AdaptivePolicy(directory, audit);
        bool neutral = false;
        for (int t = 1; t <= 15; t++)
        {
            var s = Timing(t * 1000L);
            if (t > 5)
            {
                s.P50 = 7.5;
                s.P95 = 8;
                s.P99 = 8.2;
                s.Low = 1000 / s.P99;
            }
            // Even if a cached wakeup would otherwise be the last valid point
            // of a good window, an arriving rule must not receive that credit.
            if (t == 15) policy.EndAutomaticComparison();
            neutral |= policy.Observe(s, TestContext, t <= 5 ? default : Heavy, s.ActivityStamp, true);
            if (t == 5) policy.Acquired(LearningAction.Yield, s, TestContext, Heavy, s.ActivityStamp);
        }
        Check(!neutral && !policy.ComparisonLost && policy.Model.Windows == 0 && policy.Model.Find(Target) == null,
            "a source change on the scoring tick cannot train, promote, blame or defer an automatic trial");
        var severe = Timing(16000);
        severe.P99 = 30;
        severe.Low = 33;
        Check(policy.NeedsRollback(severe, TestContext, 16000),
            "stopping the automatic comparison preserves immediate regression protection");
        policy.Stop("test");
        int firstBaseline = 0;
        for (int t = 17; t <= 35; t++)
        {
            var s = Timing(t * 1000L);
            policy.Observe(s, TestContext, default, s.ActivityStamp, true);
            if (firstBaseline == 0 && policy.Model.Samples(LearningAction.Observe) != 0) firstBaseline = t;
        }
        Check(firstBaseline == 35, "the end of the last special request still requires a clean post-release baseline");
    }

    private static void SettlementChecks()
    {
        var id = TestContext;
        var wait = new BaselineWait();
        Check(wait.Hold(id, 3000) && wait.Hold(id, 4000) && !wait.Hold(id, 5000) &&
            !wait.Applies(id with { Epoch = 20 }) && wait.Hold(id with { Epoch = 20 }, 5100),
            "the optional high-load baseline wait has a two-second cap and belongs to one foreground");
        wait = default;
        Check(wait.Hold(id, 3000) && wait.Hold(id, 3870) && !wait.Hold(id, 4740),
            "a faster policy cadence still waits at most two further scans");

        var hold = new LowDemandHold();
        var group = Heavy with { Cores = .44, Count = 4 };
        bool Falling(int t) => hold.Update(group, t * 1000, true);
        Check(!Falling(1) && !Falling(2) && !Falling(3) && !hold.Update(group with { Cores = .80 }, 4000, true) &&
            !Falling(5) && !Falling(6) && !Falling(7) && !Falling(8) && Falling(9),
            "four small workers exit after four whole seconds under the joint floor, not after a short dip");
        Check(!hold.Update(group with { Signature = 8888 }, 10000, true) && !Falling(11) && !Falling(12) &&
            !Falling(15) && !Falling(16) && !hold.Update(group, 17000, false) && !Falling(18),
            "changed membership, missed scans and an explicit or heat request break weak-demand history");
        var pause = new AdjustmentPause();
        Check(pause.Start(id.Epoch, 10000, false) == 30 && pause.Waiting(id.Epoch, 39999) &&
            !pause.Waiting(id.Epoch, 40000) && !pause.Waiting(id.Epoch + 1, 11000) &&
            pause.Start(id.Epoch, 50000, false) == 90 && pause.Start(id.Epoch, 150000, true) == 300 &&
            pause.LostComparison && pause.Start(id.Epoch, 750000, false) == 30,
            "a rebound cannot immediately readmit the same workers or delay another foreground");

        var r = new PriorityRun();
        var s = Timing(1000);
        Check(PriorityRun.Signal(s, id) && !r.Advance(s, id, 1000) && r.Advance(s, id, 2000) &&
            !r.Advance(s, id, 32000) && !r.Advance(s, id with { Chain = id.Chain + 1 }, 33000) &&
            !r.Advance(s, id with { Epoch = id.Epoch + 1 }, 34000),
            "a 30-second hole, a new presenter chain or a new foreground starts a fresh priority run");
        s.Remote = true;
        Check(!PriorityRun.Signal(s, id), "a remote session never authorizes high-priority correction");
        s.Remote = false;
        Check(!PriorityRun.Signal(s, id with { PresenterBirth = 0 }), "an unidentified child presenter cannot justify correction");
        r = default;
        r.Advance(s, id, 1000);
        var fast = new FastTelemetryPlane
        {
            ForegroundFrames = 1, Evidence = FrameEvidence.Valid, FrameCount = 150, PhiStutter = .12f, P99Ms = 30,
            DominantSwapChain = id.Chain, PresenterPid = id.Presenter
        };
        fast.Header.ForegroundPid = id.Pid;
        fast.Header.ForegroundBirth = id.Birth;
        fast.Header.ForegroundEpoch = id.Epoch;
        bool severe = r.SevereFast(fast, 1100);
        fast.DominantSwapChain++;
        Check(severe && !r.SevereFast(fast, 1100), "priority correction has a fast same-source safety fuse without a learning trial");
        bool continuous = true;
        for (int t = 2; t <= 60; t++) continuous &= r.Retain(s, id, t * 1000, true);
        Check(continuous && !r.Retain(s, id, 61000, true),
            "even continuing priority conflict has a finite sixty-second correction");
        r = default;
        r.Advance(s, id, 1000);
        s.P99 = 28;
        s.Low = 35;
        Check(!r.Retain(s, id, 2000, true), "a severe foreground regression retracts a priority correction immediately");

        // Use production pacing statistics. The first post-change second still
        // includes two seconds at 100 FPS in its rolling frame distribution.
        static Sample Paced(int fps, int second)
        {
            int changed = Math.Min(3, second);
            var intervals = new double[(3 - changed) * 100 + changed * fps];
            Array.Fill(intervals, 10d);
            Array.Fill(intervals, 1000d / fps, (3 - changed) * 100, changed * fps);
            var s = Timing((1 + second) * 1000L);
            s.Fps = fps;
            s.FrameCount = intervals.Length;
            PresentListener.PacingFromIntervals(intervals, intervals.Length, out s.Spikes,
                out s.P50, out s.P95, out s.P99, out s.Low, out s.PhiStutter, s.Bins);
            return s;
        }
        foreach (int fps in new[] { 87, 80, 65 })
        {
            var protection = new ComparisonGuard();
            protection.Arm(Paced(100, 0), 1000);
            int firstStop = -1;
            for (int second = 1; second <= 8; second++)
            {
                var paced = Paced(fps, second);
                if (protection.StopReason(paced, paced.ActivityStamp, true, false).Length > 0)
                { firstStop = second; break; }
            }
            Check(firstStop is 5 or 6, $"100 to {fps} FPS cap transition ends the trial after three seconds of confirmed pacing change");
        }
        foreach (string signal in new[] { "remote", "dpc", "disk", "missing", "gpu" })
        {
            var protection = new ComparisonGuard();
            var current = Timing(1000);
            protection.Arm(current, 1000);
            switch (signal)
            {
                case "remote": current.Remote = true; break;
                case "dpc": current.Dpc = 25; break;
                case "disk": current.Disk1Ms = 80; current.Disk1Queue = 8; break;
                case "missing": current.FrameTimingExpired = true; break;
                case "gpu": current.Gpu += 30; break;
            }
            Check(protection.StopReason(current, 2000, true, false).Length == 0 &&
                protection.StopReason(current, 4999, true, false).Length == 0 &&
                protection.StopReason(current, 5000, true, false).Length > 0 &&
                protection.StopReason(current, 6000, false, false).Length == 0,
                "sustained missing comparability ends ordinary hints without cancelling explicit/thermal policy for " + signal);
        }
        var lost = new ComparisonGuard();
        var normal = Timing(1000);
        lost.Arm(normal, 1000);
        Check(lost.StopReason(normal, 10999, true, true).Length == 0 &&
            lost.StopReason(normal, 11000, true, true).Length > 0 && lost.StopReason(normal, 11000, true, false).Length == 0,
            "an interrupted comparison never silently turns into a full-minute automatic trial");
    }

    private static void EffectChecks(string folder)
    {
        foreach (bool interrupted in new[] { false, true })
        {
            string directory = Path.Combine(folder, interrupted ? "cold-break" : "cold-wait");
            Directory.CreateDirectory(directory);
            using var audit = new BrainAudit(directory);
            using var policy = new AdaptivePolicy(directory, audit);
            var wait = new BaselineWait();
            int acquired = 0;
            bool released = false;
            for (int t = 1; t <= 15; t++)
            {
                var s = Timing(1000L * t);
                s.ProcessScanStamp = s.ActivityStamp;
                s.PhiStutter = 0;
                s.Remote = interrupted && t == 6;
                s.FrameSampleQpc = s.ActivityStamp * Stopwatch.Frequency / 1000;
                s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 1000;
                released |= policy.Observe(s, TestContext, acquired == 0 ? default : Heavy, s.ActivityStamp, true);
                if (t < 3 || acquired > 0) continue;
                if (!policy.HasBaseline(s, TestContext, s.ActivityStamp) && wait.Hold(TestContext, s.ActivityStamp)) continue;
                acquired = t;
                policy.Acquired(LearningAction.Yield, s, TestContext, Heavy, s.ActivityStamp);
            }
            Check(acquired == 5 && released != interrupted && policy.ComparisonLost == interrupted &&
                policy.Model.Samples(LearningAction.Yield) == (interrupted ? 0 : 1) &&
                policy.Model.Samples(LearningAction.Observe) == 0,
                interrupted ? "a broken first trial is not a baseline or an outcome" :
                "a cold high-load request obtains a usable baseline on the fifth sample and can back off");
        }
        // Deliberately synthetic timing. No live process, framebuffer or Windows scheduling API.
        static (bool Trained, WindowResult Result) Observe(string scenario)
        {
            var window = new LearningWindow();
            WindowResult result = default;
            bool trained = false;
            for (int t = 1; t <= 15; t++)
            {
                var s = Timing(t * 1000L);
                double before = scenario == "overlap" && t is >= 2 and <= 4 ? 12 : 10;
                double after = scenario == "overlap" ? 10 : 9;
                double tail = t <= 5 ? before : after;
                s.P99 = tail;
                s.Low = 1000 / tail;
                if (scenario == "cap" && t >= 8)
                { s.Fps = 237; s.P50 = 1000d / s.Fps; s.P95 = 4.3; }
                if (scenario == "gpu" && t == 13) s.Gpu = 85;
                if (scenario == "late-only" && t == 15 || scenario == "early" && t is >= 8 and < 15)
                    s.WorkerCores = 2.4;
                var load = t <= 5 ? default : Heavy with { Cores = s.WorkerCores };
                trained |= window.Tick(s, TestContext, load, s.ActivityStamp, true, out result);
                if (t == 5) Assert(window.Begin(LearningAction.Yield, s, TestContext, Heavy, s.ActivityStamp), "effect baseline");
            }
            return (trained, result);
        }
        Check(!Observe("overlap").Trained, "a modest transient occupying three of five overlapping observations earns no credit");
        static (bool Scored, double Reward, string Reason) Earlier(double[] values, double later,
            int prefix = 0, bool natural = false)
        {
            var probe = new LearningWindow();
            int step = values.Length switch { 3 => 1800, 4 => 1250, _ => 1000 };
            long now = 0;
            for (int i = -prefix; i < values.Length; i++)
            {
                var point = Timing(now += step);
                point.P99 = values[Math.Max(0, i)];
                point.Low = 1000 / point.P99;
                probe.Tick(point, TestContext, default, now, true, out _);
                if (i == values.Length - 1 && !natural)
                    Assert(probe.Begin(LearningAction.Yield, point, TestContext, Heavy, now), "ordered baseline admitted");
            }
            for (int i = 0; i < 10; i++)
            {
                var point = Timing(now += 1000);
                point.P99 = later;
                point.Low = 1000 / later;
                if (probe.Tick(point, TestContext, natural ? default : Heavy, now, true, out var score))
                    return (true, score.Reward, "");
            }
            return (false, 0, probe.Rejection);
        }
        var prematureGain = Earlier([14, 14, 14, 12, 13.5], 12);
        var prematureLoss = Earlier([12, 12, 12, 14, 12.5], 14);
        Check(!prematureGain.Scored && !prematureLoss.Scored && prematureGain.Reason == prematureLoss.Reason &&
            prematureGain.Reason.Contains("同向变化"),
            "an earlier change reaching the later median is neither a benefit nor a penalty");
        Check(!Earlier([14, 14, 14, 12, 13.5], 12, prefix: 2).Scored &&
            !Earlier([14, 14, 14, 12, 13.5], 12, natural: true).Scored &&
            !Earlier([14, 14, 12, 13.5], 12).Scored,
            "pre-period ordering survives a wrapped ring, natural-window updates and a four-point baseline");
        Check(Earlier([14, 12, 14, 14, 13.5], 12).Reward > .04 &&
            Earlier([14, 14, 14, 13, 13.5], 12).Reward > .04 &&
            Earlier([14, 12, 13.5], 12).Reward > .04,
            "an unordered dip, a later distinct gain and a three-point baseline cannot invent an earlier trend");
        static (bool Scored, double Reward, string Reason) Cadence(string scenario)
        {
            var probe = new LearningWindow();
            for (int t = 1; t <= 15; t++)
            {
                var point = Timing(t * 1000);
                bool spike = t == (scenario == "previous" ? 6 : 5);
                bool rise = scenario == "late" ? t >= 12 : scenario == "steady" ? t >= 6 : t == 7;
                point.Spikes = spike && scenario != "unconfirmed" ? 1 : 0;
                point.Fps = spike ? 96 : rise ? 110 : t <= 5 ? 100 : 105;
                point.P50 = t <= 5 ? 10 : 9.1;
                point.P95 = point.P50 * 1.02;
                if (scenario == "missing" && t == 1) point.P50 = double.NaN;
                if (scenario == "unclear" && t > 7) point.P50 = 9.9;
                point.P99 = t <= 5 ? 14 : scenario == "conflict" ? 16 : 12.6;
                point.Low = 1000 / point.P99;
                if (scenario == "cost" && t > 5) point.WorkerCores = 2.4;
                var load = t <= 5 ? default : Heavy with { Cores = point.WorkerCores };
                if (probe.Tick(point, TestContext, load, point.ActivityStamp, true, out var score))
                    return (true, score.Reward, "");
                if (t == 5) Assert(probe.Begin(LearningAction.Yield, point, TestContext, Heavy, point.ActivityStamp),
                    "pre-spike timing baseline");
                if (t > 5 && !probe.Evaluating) break;
            }
            return (false, 0, probe.Rejection);
        }
        Check(Cadence("single").Reward > .04 && Cadence("previous").Reward > .04,
            "a transient FPS rebound after an observed spike can still earn a verified tail improvement");
        Check(!Cadence("unconfirmed").Scored && !Cadence("missing").Scored && !Cadence("unclear").Scored &&
            !Cadence("conflict").Scored,
            "a missing spike, incomplete P50 baseline, ambiguous or opposite typical frames prevent recovery credit");
        Check(Cadence("steady").Reason.Contains("3 秒") && Cadence("late").Reason.Contains("3 秒"),
            "three seconds of changed pacing invalidates a trial even on its exact scoring tick");
        var costly = Cadence("cost");
        Check(costly.Scored && costly.Reward <= .04,
            "a faster median after a spike cannot bypass the measured cost to the worker");
        Check(!Observe("cap").Trained && !Observe("gpu").Trained, "pacing changes and major GPU load transitions cannot earn credit");
        var early = Observe("early");
        var late = Observe("late-only");
        Check(early.Trained && late.Trained && Math.Abs(early.Result.MeanCoreLoss - .35) < 1e-6 &&
            Math.Abs(late.Result.MeanCoreLoss - .05) < 1e-6 && early.Result.Reward < .04 && late.Result.Reward > .04,
            "whole-window CPU cost sees sustained loss despite a recovered last point and tolerates an isolated final dip");
        foreach (bool rewind in new[] { false, true })
        {
            var window = new LearningWindow();
            int done = 0;
            double cost = 0;
            for (int t = 1; t <= 16; t++)
            {
                var s = Timing(1000L * t);
                s.ProcessScanStamp = t is 9 or 15 ? (t - 1) * 1000L : s.ActivityStamp;
                if (rewind && t == 11) s.ProcessScanStamp = 9000;
                if (t is 8 or 9) s.WorkerCores = 2.4; // one dip, then a cached publication
                if (window.Tick(s, TestContext, t <= 5 ? default : Heavy with { Cores = s.WorkerCores },
                    s.ActivityStamp, true, out var result))
                { done = t; cost = result.MeanCoreLoss; }
                if (t == 5) Assert(window.Begin(LearningAction.Yield, s, TestContext, Heavy, s.ActivityStamp), "CPU scan clock baseline");
            }
            Check(rewind ? done == 0 : done == 16 && Math.Abs(cost - .4 / 9) < 1e-6,
                rewind ? "backward process timestamps abort comparison" :
                "cached process counters cannot duplicate CPU cost or close a comparison prematurely");
        }

        var delays = new TrialDelays();
        var x = DecisionContext.From(Timing(1000), 4);
        var action = LearningAction.Yield;
        Check(delays.Record(Target, TestContext, x, action, 10000, false) == 30 &&
            delays.Waiting(Target, TestContext, x, action, 39999) &&
            !delays.Waiting(Target, TestContext, x, action, 40000),
            "a neutral trial waits 30 s with a precise expiry");
        Check(delays.Record(Target, TestContext, x, action, 50000, false) == 90 &&
            !delays.Waiting(Guid.NewGuid(), TestContext, x, action, 55000) &&
            !delays.Waiting(Target, TestContext with { Epoch = 25 }, x, action, 55000) &&
            !delays.Waiting(Target, TestContext, x with { Performance = .34 }, action, 55000) &&
            !delays.Waiting(Target, TestContext, x, LearningAction.Efficiency, 55000) &&
            delays.Record(Target, TestContext, x, action, 160000, false) == 300,
            "longer retry limits remain local to the same process, context, load and type of intervention");
        Check(delays.Record(Target, TestContext, x, action, 470000, true) == 0 &&
            delays.Record(Target, TestContext, x, action, 480000, false) == 30 &&
            delays.Record(Target, TestContext, x, action, 1080001, false) == 30,
            "a successful trial or a ten-minute gap clears the escalation of retry delays");

        string washoutPath = Path.Combine(folder, "competition-washout");
        Directory.CreateDirectory(washoutPath);
        using (var audit = new BrainAudit(washoutPath))
        using (var policy = new AdaptivePolicy(washoutPath, audit))
        {
            int firstCleanWindow = -1;
            for (int t = 1; t <= 30; t++)
            {
                var s = Timing(t * 1000L);
                if (t == 6) policy.Stop("test");
                // Release requested at 6 s, only confirmed at 11 s. The first possible
                // unmodified frame window is 15 s. Baseline ends at 19 s, evaluation at 29 s.
                policy.Observe(s, TestContext, t is >= 6 and <= 10 ? Heavy : default,
                    s.ActivityStamp, t < 6 || t > 10);
                if (t == 5) policy.Acquired(action, s, TestContext, Heavy, s.ActivityStamp);
                if (firstCleanWindow < 0 && policy.Model.Samples(LearningAction.Observe) > 0) firstCleanWindow = t;
            }
            Check(firstCleanWindow == 29 && policy.Model.Samples(LearningAction.Yield) == 0,
                "washout begins at the verified release and an interrupted action cannot enter either model");
        }

        foreach (var scenario in new[] { "neutral", "natural", "good", "shared", "explicit", "worse" })
        {
            string path = Path.Combine(folder, "competition-" + scenario);
            Directory.CreateDirectory(path);
            using var audit = new BrainAudit(path);
            using var policy = new AdaptivePolicy(path, audit);
            if (scenario == "natural")
                for (int i = 0; i < 40; i++) policy.Model.Observe(LearningAction.Observe, x, .32, 1);
            bool release = false;
            for (int t = 1; t <= 15; t++)
            {
                var s = Timing(t * 1000L);
                if (t > 5)
                {
                    s.P99 = scenario == "neutral" ? 10 : scenario == "worse" ? 12 : 7.5;
                    s.Low = 1000d / s.P99;
                }
                release |= policy.Observe(s, TestContext, t <= 5 ? default : Heavy, s.ActivityStamp, true);
                if (t == 5) policy.Acquired(action, s, TestContext, Heavy, s.ActivityStamp,
                    regular: scenario != "explicit", promote: scenario != "shared");
            }
            var current = Timing(15000);
            policy.Describe(current, 15000, false, false, "");
            Check(current.BaselineWindows == (scenario == "natural" ? 40 : 0) && current.EfficiencyWindows == 0 &&
                current.YieldWindows == (scenario == "explicit" ? 0 : 1) &&
                release == (scenario is "neutral" or "natural") &&
                policy.Delayed(Target, TestContext, x, action, 15001) == release &&
                (policy.Model.Find(Target)?.YieldWins ?? 0) == (scenario == "good" ? 1 : 0) &&
                policy.IsProtected(Target) == (scenario == "worse"),
                "outcome updates, release, cooldown and promotion stay distinct for " + scenario);
            Check(policy.NeedsRollback(current, TestContext with { Chain = 999 }, 15001) == (scenario != "explicit"),
                "a new chain ends only an automatic measured intervention for " + scenario);
            policy.Enabled = false;
            Assert(!policy.Delayed(Target, TestContext, x, action, 15001), "disabling learning clears neutral retry memory");
        }
    }
}
