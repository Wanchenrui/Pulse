#nullable enable
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Pulse;

internal static partial class Test
{
    private static Sample Timing(long now) => new()
    {
        ForegroundPid = 157, ForegroundFrames = true, GameForeground = true,
        FrameCount = 300, Fps = 100, Low = 100, P50 = 9, P95 = 10, P99 = 10,
        ActivityStamp = now, PCore = 76, ECore = 49, Cpu = 57, Gpu = 48, Commit = 59,
        WorkerCores = 4, PhiStutter = .04, Down = 700
    };

    private static readonly ContextIdentity TestContext = new(157, 100000, 10, 150, ThermalStage.Normal, true, false, 201, 100100);
    private static readonly Guid Target = AdaptivePolicy.KeyForPath(@"D:\batch\worker.exe");
    private static readonly CandidateLoad Heavy = new(Target, 4, 2, 123456);

    // A three-second 24 Hz trace. Four short catch-up intervals compensate one slow
    // frame, keeping both total duration and the most recent second at 24 Hz.
    private static void MediaTrace(Sample sample, double longestMs)
    {
        const double period = 1000d / 24;
        double[] intervals = new double[72];
        Array.Fill(intervals, period);
        intervals[7] = longestMs;
        Array.Fill(intervals, (5 * period - longestMs) / 4, 8, 4);
        Assert(intervals.Min() > 0 && Math.Abs(intervals.Sum() - 3000) < .001, "valid 24 Hz test timeline");
        sample.Fps = 24;
        sample.FrameCount = intervals.Length;
        PresentListener.PacingFromIntervals(intervals, intervals.Length, out sample.Spikes,
            out sample.P50, out sample.P95, out sample.P99, out sample.Low, out sample.PhiStutter, sample.Bins);
    }

    private static void AdaptiveChecks(string folder)
    {
        static string Dir(string folder, string name)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(path);
            return path;
        }

        using (var unique = new ProcessBook { Channel = ".BrainTests." + Guid.NewGuid().ToString("N") })
        {
            System.Runtime.InteropServices.Marshal.SetLastPInvokeError(5);
            Check(!unique.CheckPulse2Mutex(), "a prior access-denied error cannot simulate a competing Pulse controller");
        }
        Check(new BrainConfig() is { DryRun: true, AllowJobAssignment: false, GentleTrim: false },
            "new installs start in observation mode without irreversible Job membership");
        foreach (var dryRun in new[] { false, true })
        {
            string previous = """{"dryRun":false,"games":true,"media":false,"thermal":true,"qosHealer":true,"antiHijack":true,"memoryShield":true,"gentleTrim":true,"jobGovernor":true,"whitelist":["exclude.exe"]}""";
            if (dryRun) previous = previous.Replace("\"dryRun\":false", "\"dryRun\":true");
            var old = JsonSerializer.Deserialize(previous, Json.Default.BrainConfig)!;
            var roundtrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(old, Json.Default.BrainConfig), Json.Default.BrainConfig)!;
            Check(old.DryRun == dryRun && roundtrip.DryRun == dryRun && !old.GentleTrim && !old.AllowJobAssignment &&
                roundtrip is { GentleTrim: false, AllowJobAssignment: false, JobGovernor: true, Media: false, MemoryShield: true,
                    Learning: true, Daily: true, Whitelist: ["exclude.exe"] } && RuleBook.Validate(roundtrip) == null,
                "v3.1 policy upgrade preserves mode and protections, dryRun=" + dryRun);
        }
        string coldDir = Dir(folder, "untrusted-thermal");
        var fake = new FakeSchemeAccess();
        for (int i = 0; i < 3; i++) fake.Values[WindowsPowerSchemeAccess.SlotGuids[i]] = i == 2 ? 2u : 0;
        var idleAudit = new BrainAudit(coldDir);
        var policyNoSensor = new ThermalPolicy();
        var guardRules = new RuleBook(idleAudit);
        var thermalConfig = new BrainConfig { DryRun = false, Rules = [
            new() { Id = "hot", Metric = "cpuTemp", Seconds = 1, DryRun = false, Action = "cool" },
            new() { Id = "yield", Metric = "cpuTemp", Seconds = 1, DryRun = false, Action = "yield" }] };
        bool observedWithoutWriting = true;
        using (var coord = new PowerCoordinator(coldDir, fake, idleAudit))
        {
            for (int t = 0; t < 120; t++)
            {
                long utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var phantom = new Sample { CpuTemp = 101, Throttled = true, Cpu = 98, WorkerCores = 16,
                    CpuStamp = utcMs, CpuSource = t < 40 ? "" : t < 80 ? "ACPI" : "Windows · 频率估计" };
                guardRules.Step(phantom, thermalConfig, t * 1000L, false);
                policyNoSensor.Step(phantom, t * 1000L, utcMs, true);
                coord.Tick(policyNoSensor, true, t * 1000L, true, false, false);
                observedWithoutWriting &= !guardRules.CoolRequested && !guardRules.YieldRequested &&
                    policyNoSensor is { Fresh: false, Stage: ThermalStage.Normal };
            }
        }
        Check(observedWithoutWriting && fake is { Applies: 0, Writes: 0 } && !Directory.EnumerateFiles(coldDir, "*.wal").Any(),
            "two minutes without HWiNFO: no power, boost, user-rule or overlay changes even for a 101 C proxy");
        string logDir = Dir(folder, "diagnostic-queue");
        using (var log = new BrainAudit(logDir, buffered: true))
        {
            for (int i = 0; i < 120; i++) log.Add("audit-" + i, "test", "ok", true, []);
            log.Logging = false;
            log.Add("private", "test", "ok", true, []);
            Check(log.History()[0].Rule == "private" && !log.Failed, "async diagnostics remain immediately readable in memory");
        }
        using (var log = new BrainAudit(logDir))
        {
            var restoredLog = log.History();
            Check(!log.Failed && restoredLog.Length == 100 && restoredLog[0].Rule == "audit-119" &&
                restoredLog[99].Rule == "audit-20", "audit drain ordered and bounded, logging disabled stays off disk");
        }
        Check(!SceneClassifier.IsPlayerName("Spotify.exe") && SceneClassifier.IsPlayer("Spotify.exe"),
            "music player protected without forcing video mode");

        foreach (var name in new[] { "WeChatAppEx.exe", "msedgewebview2.exe", "CefSharp.BrowserSubprocess.exe",
            "HuyaPc.exe", "PotPlayerMini64.exe", "chrome.exe", "obs64.exe", "Discord.exe", "QtWebEngineProcess.exe",
            "DesktopMgr64.exe", "vgtray.exe", "ffmpeg.exe", "wallpaper64.exe", "League of Legends.exe" })
        {
            using var book = new ProcessBook();
            var row = new JobRecord(4242, 10, name);
            bool rejected = true;
            foreach (var purpose in Enum.GetValues<MutationPurpose>())
                rejected &= JobSafety.CheckMutation(row, book, 88, [], purpose) is
                    MutationDisposition.DenyCompanion or MutationDisposition.DenyGame or MutationDisposition.DenyProtected;
            Check(rejected && !JobSafety.AllowedImage(@"D:\tools\" + name), "all mutation routes reject " + name);
        }
        using (var book = new ProcessBook())
        {
            var row = new JobRecord(91, 100, "guest.exe");
            book.All[row.Id] = row;
            Sample context = new() { ProtectedPids = [91], ActivityStamp = 1000 };
            book.RefreshActivity(context, 1000);
            Check(row.MediaProtected && JobSafety.CheckMutation(row, book, 88, [], MutationPurpose.AntiHijack)
                == MutationDisposition.DenyCompanion, "off-screen active cluster protected without a known file name");
            context.ProtectedPids = [];
            book.RefreshActivity(context, 12500);
            Check(row.MediaProtected && !book.ActivityCurrent, "stale activity cannot remove a recent protection");
            context.ActivityStamp = 13000;
            book.RefreshActivity(context, 13000);
            Check(!row.MediaProtected && book.ActivityCurrent, "cluster has a finite exit hold");
            foreach (string signal in new[] { "decode", "audio", "encode", "compute" })
            {
                var next = new JobRecord(92, 200, "newhost.exe");
                book.All[92] = next;
                Sample active = new() { ActivityStamp = 15000 };
                if (signal == "decode") active.DecodePids = [92];
                if (signal == "audio") active.AudioPids = [92];
                if (signal == "encode") active.EncodePids = [92];
                if (signal == "compute") active.ComputePids = [92];
                book.RefreshActivity(active, 15000);
                Check(next.MediaProtected, "activity protects " + signal + " process across monitors");
            }
            book.ObserveForeground(91, 100, 20000);
            context.ActivityStamp = 109999;
            book.RefreshActivity(context, 109999);
            bool held = row.RecentForeground;
            context.ActivityStamp = 110000;
            book.RefreshActivity(context, 110000);
            Check(held && !row.RecentForeground, "foreground protected for 90 s even without a later process scan");
            var reused = new JobRecord(91, 101, "another.exe");
            book.All[91] = reused;
            book.ObserveForeground(91, 100, 120000);
            Check(!reused.RecentForeground && book.All[91].Birth == 101, "reused PID cannot inherit stale focus");
            Check(JobSafety.CheckMutation(row, book, 88, [], MutationPurpose.Packing) == MutationDisposition.DenyNotProven,
                "stale snapshot identities fail before opening a worker");
            book.ObserveForeground(1001, 907, 120100);
            book.ObserveForeground(1002, 908, 120200);
            book.All[1001] = new JobRecord(1001, 907, "brief-focus.exe");
            book.All[1002] = new JobRecord(1002, 909, "other.exe");
            book.RefreshActivity(new Sample { ActivityStamp = 122000 }, 122000);
            Check(book.All[1001].RecentForeground && !book.All[1002].RecentForeground,
                "fast switch before first process scan protects the seen birth but not a reused PID");
            var child = new JobRecord(1003, 930, "python.exe") { Parent = 1001, HasValidCpuDelta = true, Cores = 1 };
            book.All.Add(child.Id, child);
            Check(JobSafety.CheckMutation(child, book, 91, [], MutationPurpose.Packing) == MutationDisposition.DenyTreeConflict,
                "recent focus protects a descendant worker before any native process open");
            var manager = new JobRecord(1004, 800, "suite.exe");
            book.All.Add(manager.Id, manager);
            child.Parent = book.All[1001].Parent = manager.Id;
            book.ObserveForeground(1001, 907, 123000);
            book.RefreshActivity(new Sample { ActivityStamp = 123100 }, 123100);
            Check(manager.RecentFamily && JobSafety.CheckMutation(child, book, 91, [], MutationPurpose.Packing) ==
                MutationDisposition.DenyTreeConflict, "sibling worker of a recently focused application is protected");
            book.RefreshActivity(new Sample { ActivityStamp = 213100 }, 213100);
            Check(!manager.RecentFamily, "application family protection ends after 90 seconds without focus");
            manager.Parent = 1005;
            book.All.Add(1005, new JobRecord(1005, 20, "explorer.exe"));
            book.ObserveForeground(1001, 907, 213200);
            book.RefreshActivity(new Sample { ActivityStamp = 213300 }, 213300);
            Check(manager.RecentFamily && !book.All[1005].RecentFamily, "recent focus does not span unrelated Explorer launches");
        }
        Check(JobSafety.RendererRole("program --type=\"gpu-process\"") &&
            JobSafety.RendererRole("tool --type 'renderer'") && JobSafety.RendererRole("host --type=utility") &&
            !JobSafety.RendererRole("worker --type=compiler"), "renderer role guard also handles quoted and separated arguments");
        Check(ProcessBook.HardFaultRate(100, 125, 2500, true) == 10 &&
            double.IsNaN(ProcessBook.HardFaultRate(100, 50, 2500, true)) &&
            double.IsNaN(ProcessBook.HardFaultRate(0, 999, 1000, false)), "hard fault rates reject counter reset and first observations");
        var media = Timing(2000);
        media.MediaForeground = media.MediaPlayback = true;
        media.GameForeground = false;
        MediaTrace(media, 90);
        Check(media.P99 == 90 && media.PhiStutter == 0 && media.Spikes == 0 && !LearningWindow.IsStuttering(media) &&
            !HybridJobScheduler.PermitBatch(media, .7, ThermalStage.Normal, false),
            "one 90 ms interval in a 24 Hz trace falls below the real slow-frame threshold");
        MediaTrace(media, 180);
        Check(double.IsNaN(media.Low) && media.Spikes == 1 && media.PhiStutter > .02 &&
            LearningWindow.HasTiming(media) && LearningWindow.IsStuttering(media) && LearningWindow.Tail(media) == 180 &&
            HybridJobScheduler.PermitBatch(media, .7, ThermalStage.Normal, false),
            "72-frame media window uses P99 without manufacturing a 1% low");
        MediaTrace(media, 48);
        Check(!LearningWindow.IsStuttering(media) && !HybridJobScheduler.PermitBatch(media, .7, ThermalStage.Normal, false),
            "stable 24 fps content cannot trigger pressure action based on CPU alone");
        MediaTrace(media, 180); media.ForegroundFrames = false;
        Check(!LearningWindow.HasTiming(media) && !HybridJobScheduler.PermitBatch(media, .7, ThermalStage.Normal, false),
            "no application frames are not evidence of smoothness or contention");
        media.ForegroundFrames = true;
        media.Loss = 7;
        Check(!HybridJobScheduler.PermitBatch(media, .7, ThermalStage.Normal, false),
            "stream network loss is not CPU scheduling evidence");
        var idle = Timing(15000);
        idle.PCore = 28; idle.Cpu = 92; idle.PhiStutter = 0;
        Check(!HybridJobScheduler.PermitBatch(idle, 1, ThermalStage.Normal, false),
            "smooth foreground and idle P cores override high whole-machine utilization");
        idle.GameForeground = false; idle.PCore = 88;
        Check(!HybridJobScheduler.PermitBatch(idle, 1, ThermalStage.Normal, false), "daily high load alone never changes scheduling");
        idle.PhiStutter = .08;
        Check(HybridJobScheduler.PermitBatch(idle, .65, ThermalStage.Normal, false), "measured foreground contention is actionable outside games");
        Sample cold = new() { ActivityStamp = 2000 };
        bool safe = MemoryShield.SafeContext(cold, 2100);
        cold.MediaPlayback = true;
        Check(safe && !MemoryShield.SafeContext(cold, 2100), "background playback disallows memory hints even to unrelated candidates");
        cold.MediaPlayback = false; cold.EncodePids = [88];
        Check(!MemoryShield.SafeContext(cold, 2100), "stream encoding disallows memory hints");
        cold.EncodePids = [];
        cold.AudioPeak = 1;
        Check(!MemoryShield.SafeContext(cold, 2100), "unknown audible source blocks page-priority hints");
        cold.AudioPeak = 0;
        Check(!MemoryShield.SafeContext(cold, 7200), "missing attribution prevents cold-page eviction");
        var classify = new SceneClassifier();
        Sample scene = new();
        void Scene(long tick, string name) => classify.SetScene(scene, name, name, tick, "", false);
        Scene(0, "Daily"); Scene(1000, "Media"); Scene(3499, "Media");
        bool stayed = scene.Scene == "Daily";
        Scene(3500, "Media");
        Check(stayed && scene.Scene == "Media", "2.5 s media entry dwell");
        Scene(4000, "Daily"); Scene(11999, "Daily");
        stayed = scene.Scene == "Media";
        Scene(12000, "Daily");
        Check(stayed && scene.Scene == "Daily", "8 s exit dwell suppresses one-second scene oscillation");

        var window = new LearningWindow();
        void Prime()
        {
            window.Reset("");
            for (int t = 1; t <= 4; t++) window.Tick(Timing(t * 1000), TestContext, default, t * 1000, true, out _);
            Assert(window.Begin(LearningAction.Yield, Timing(4000), TestContext, Heavy, 4000), "synthetic action starts with clean baseline");
        }
        Prime();
        int rewards = 0;
        WindowResult result = default;
        for (int t = 5; t <= 14; t++)
        {
            var sample = Timing(t * 1000);
            sample.P99 = t <= 6 ? 100 : 7;
            sample.Low = t <= 6 ? 10 : 1000d / 7;
            if (window.Tick(sample, TestContext, Heavy, t * 1000, true, out result)) rewards++;
        }
        Check(rewards == 1 && result is { Action: LearningAction.Yield, BeforeMs: 10, Weight: > .99 } &&
            Math.Abs(result.AfterMs - 7) < .01 && Math.Abs(result.Reward - .29) < .001,
            "two transient seconds omitted; eight overlapping snapshots form one weighted observation");
        foreach (string noise in new[] { "epoch", "birth", "chain", "presenter", "presenter-reused", "thermal",
            "missing", "loading", "idle", "swap", "other-load", "unknown-load",
            "WHEA", "audio", "delayed", "cap", "remote", "loss", "throughput", "unknown-network", "disabled" })
        {
            Prime();
            bool trained = false;
            for (int t = 5; t <= 14; t++)
            {
                long now = t * 1000;
                var sample = Timing(now);
                var id = TestContext;
                var load = Heavy;
                bool allowed = true;
                if (t == 9)
                {
                    switch (noise)
                    {
                        case "epoch": id = id with { Epoch = 11 }; break;
                        case "birth": id = id with { Birth = 1 }; break;
                        case "chain": id = id with { Chain = 151 }; break;
                        case "presenter": id = id with { Presenter = 202 }; break;
                        case "presenter-reused": id = id with { PresenterBirth = 101000 }; break;
                        case "thermal": id = id with { Stage = ThermalStage.Mild }; break;
                        case "missing": sample.ForegroundFrames = false; break;
                        case "loading": sample.IsLoadingScreen = true; break;
                        case "idle": load = load with { Cores = .15 }; break;
                        case "swap": load = load with { Signature = 555 }; break;
                        case "other-load": sample.WorkerCores = 7; break;
                        case "unknown-load": sample.WorkerCores = double.NaN; break;
                        case "WHEA": sample.HardwareNoise = true; break;
                        case "audio": sample.AudioGlitch = true; break;
                        case "delayed": now = 10300; break;
                        case "cap": sample.Fps = 60; sample.P50 = 16.67; sample.P95 = 16.8; break;
                        case "remote": sample.Remote = true; break;
                        case "loss": sample.MediaForeground = true; sample.Loss = 5; break;
                        case "throughput": sample.MediaForeground = true; sample.Down = 1; break;
                        case "unknown-network": sample.MediaForeground = true; sample.Down = double.NaN; break;
                        case "disabled": allowed = false; break;
                    }
                }
                trained |= window.Tick(sample, id, load, now, allowed, out _);
            }
            Check(!trained && !window.Evaluating, "contaminated observation rejected: " + noise);
        }
        var onset = Timing(1000); onset.P99 = 55; onset.PhiStutter = .15;
        Check(LearningWindow.Severe(10, onset), "emergency fuse independent of learning eligibility");
        string disabled = Dir(folder, "disabled");
        using (var noTraining = new AdaptivePolicy(disabled, idleAudit) { Enabled = false })
        {
            for (int t = 1; t <= 16; t++) noTraining.Observe(Timing(t * 1000), TestContext, default, t * 1000, true);
            noTraining.MemoryObservation(Target, true, true, 16000);
            Check(noTraining.Model.Windows == 0 && noTraining.Model.Find(Target) == null && !noTraining.MemoryEligible(Target),
                "disabled learning retains runtime safety cooldown without recording new behavior");
            noTraining.Acquired(LearningAction.Yield, Timing(16000), TestContext, Heavy, 16000);
            var fast = new FastTelemetryPlane { ForegroundFrames = 1, FrameCount = 175, P99Ms = 25, PhiStutter = .09f,
                DominantSwapChain = TestContext.Chain, Evidence = FrameEvidence.Valid, PresenterPid = TestContext.Presenter };
            fast.Header.ForegroundPid = TestContext.Pid;
            fast.Header.ForegroundBirth = TestContext.Birth;
            fast.Header.ForegroundEpoch = TestContext.Epoch;
            var sampled = Timing(16000);
            sampled.PresentPid = TestContext.Presenter;
            sampled.FrameEpoch = TestContext.Epoch;
            sampled.FrameChain = TestContext.Chain;
            bool consistent = BrainEngine.SameFrameSource(sampled, fast);
            sampled.PresentPid++;
            bool replaced = !BrainEngine.SameFrameSource(sampled, fast);
            sampled.PresentPid--;
            sampled.FrameEpoch++;
            bool switched = !BrainEngine.SameFrameSource(sampled, fast);
            sampled.FrameEpoch--;
            sampled.FrameChain++;
            Check(consistent && replaced && switched && !BrainEngine.SameFrameSource(sampled, fast),
                "a fast-plane update during slow sampling cannot relabel older frame data with a different presenter or source");
            Check(noTraining.SevereFast(fast, 16100), "100 ms emergency sample works with learning disabled");
            fast.Header.ForegroundBirth++;
            bool ignored = !noTraining.SevereFast(fast, 16100);
            fast.Header.ForegroundBirth--;
            fast.DominantSwapChain++;
            ignored &= !noTraining.SevereFast(fast, 16100);
            fast.DominantSwapChain--;
            fast.PresenterPid++;
            ignored &= !noTraining.SevereFast(fast, 16100);
            fast.PresenterPid--;
            fast.IsLoadingScreen = 1;
            ignored &= !noTraining.SevereFast(fast, 16100);
            fast.IsLoadingScreen = 0;
            noTraining.Stop("released");
            Check(ignored && !noTraining.SevereFast(fast, 16100), "no fast attribution to a replaced PID, chain, loading screen or completed action");
        }
        Check(!Directory.EnumerateFiles(disabled, "brain-model*").Any(), "disabled behavior collection leaves no model file");

        var model = new AdaptiveModel();
        long sec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var x = DecisionContext.From(Timing(1000), 4);
        Check(AdaptivePolicy.Choose(model, Target, x, true, sec) == LearningAction.Yield,
            "cold start cannot open CPU sets or limits");
        for (int i = 0; i < 40; i++)
        {
            model.Observe(LearningAction.Observe, x, .01, 1);
            model.Observe(LearningAction.Yield, x, .31, .95);
        }
        var individual = model.Ensure(Target, sec)!;
        individual.YieldWins = 4;
        Check(AdaptivePolicy.Choose(model, Target, x, true, sec) == LearningAction.Yield,
            "a strong global model cannot skip a program's five-window minimum");
        individual.YieldWins = 5;
        Check(AdaptivePolicy.Choose(model, Target, x, true, sec) == LearningAction.Efficiency &&
            AdaptivePolicy.Choose(model, Target, x, false, sec) == LearningAction.Yield,
            "credible contextual improvements enable stronger actions only on eligible workers");
        Check(AdaptivePolicy.Choose(model, Guid.NewGuid(), x, true, sec) == LearningAction.Yield,
            "other executables cannot inherit promotion");
        individual.ExemptUntil = sec + 30 * 86400;
        Check(AdaptivePolicy.Choose(model, Target, x, true, sec) == LearningAction.Observe,
            "learner cannot override user protection");
        int count = model.Windows;
        Check(!model.Observe(LearningAction.Yield, x, double.NaN, 1) &&
            !model.Observe(LearningAction.Yield, x, .8, 1) && !model.Observe(LearningAction.Yield, x, .4, 0) &&
            !model.Observe(LearningAction.Yield, x with { Cpu = double.NaN }, .4, 1) && model.Windows == count,
            "NaN, unbounded and zero-weight observations are rejected");
        var snapshot = model.Export(sec);
        var restored = AdaptiveModel.Import(snapshot, sec);
        Check(restored.Windows == 80 && restored.Find(Target)!.ExemptUntil == individual.ExemptUntil &&
            restored.Predict(LearningAction.Yield, x) == model.Predict(LearningAction.Yield, x) && snapshot.Length < 49152,
            "bounded snapshot preserves all sufficient statistics and opt-outs");
        var expired = AdaptiveModel.Import(snapshot, sec + 8 * 86400);
        Check(expired.Samples(LearningAction.Yield) == 0 && expired.Find(Target)!.YieldWins == 0 &&
            expired.Find(Target)!.ExemptUntil > sec + 8 * 86400, "stale evidence expires while 30-day opt-outs survive");
        snapshot[39] ^= 1;
        bool rejectedCrc = false;
        try { AdaptiveModel.Import(snapshot, sec); } catch (InvalidDataException) { rejectedCrc = true; }
        Check(rejectedCrc, "CRC rejects a corrupted model before it can drive actions");
        for (int i = 0; i < 3; i++) model.Observe(LearningAction.Efficiency, x, -.3, 1);
        Check(model.Rollbacks == 1 && model.Samples(LearningAction.Yield) == 0 &&
            model.Samples(LearningAction.Observe) == 40 && individual.ExemptUntil > sec && individual.YieldWins == 0,
            "three negative windows discard promotion parameters without dropping baseline or opt-outs");
        var repeated = new ContextModel();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long begin = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20000; i++) repeated.Update(x, .09, .95);
        double micro = Stopwatch.GetElapsedTime(begin).TotalMicroseconds / 20000;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var estimate = repeated.Predict(x);
        Check(estimate.Mean is > .08 and < .10 && estimate.Uncertainty is > 0 and < .03,
            "20,000 collinear updates remain finite, regularized and bounded");
        Console.WriteLine($"   Regression update: {micro:F3} us average, {bytes} managed bytes per 20,000 calls");
        string modelPath = Dir(folder, "adaptive");
        var audit = new BrainAudit(modelPath);
        using (var policy = new AdaptivePolicy(modelPath, audit))
        {
            for (int t = 1; t <= 14; t++)
            {
                var sample = Timing(t * 1000);
                if (t > 4) { sample.P99 = 7; sample.Low = 1000d / 7; }
                policy.Observe(sample, TestContext, t <= 4 ? default : Heavy, t * 1000, true);
                if (t == 4) policy.Acquired(LearningAction.Yield, sample, TestContext, Heavy, t * 1000);
            }
            Check(policy.Model.Find(Target)!.YieldWins == 1 && policy.Model.Samples(LearningAction.Yield) == 1,
                "intervention updates the model and target history from the same evidence");
            policy.MemoryObservation(Target, true, true, 18000);
            policy.MemoryObservation(Target, true, true, 1000000);
            Check(policy.Model.Find(Target)!.ReboundRisk > .35 &&
                policy.Model.Find(Target)!.MemoryCooldown >= sec + 29 * 86400,
                "repeat hard-fault rebound prevents page-priority reapplication for 30 days");
        }
        using (var reload = new AdaptivePolicy(modelPath, audit))
        {
            Check(reload.Model.Samples(LearningAction.Yield) == 1 && !reload.MemoryEligible(Target),
                "asynchronous checkpoint drained on disposal and loaded with real DPAPI");
        }
        string file = Path.Combine(modelPath, "brain-model.bin");
        var bytesOnDisk = File.ReadAllBytes(file);
        Check(!Encoding.UTF8.GetString(bytesOnDisk).Contains("worker.exe") && !Encoding.Unicode.GetString(bytesOnDisk).Contains("worker.exe"),
            "snapshot contains no plaintext executable paths");
        File.WriteAllBytes(file, [1, 2, 3]);
        using (var store = new ModelStore(modelPath))
        {
            var repaired = store.Load(sec + 20);
            Check(store.Recovered && !store.Invalid && repaired.Samples(LearningAction.Yield) == 1 &&
                repaired.Find(Target)!.MemoryCooldown >= sec + 29 * 86400,
                "tampered primary falls back to verified daily copy including latest cooldown");
        }
        string brokenPath = Dir(folder, "broken-model");
        File.WriteAllBytes(Path.Combine(brokenPath, "brain-model.bin"), [1, 2, 3]);
        using (var broken = new AdaptivePolicy(brokenPath, audit))
            Check(broken.Invalid && broken.IsProtected(Target), "no verified model means no new target admission");
        var tag = new FeedbackTarget(32, 900, Target, "worker.exe", 3000, 2500, 1, 101, 5);
        Check(!tag.Stable(3200) && !tag.Stable(4300) && (tag with { Seen = 4300 }).Stable(4300) && !tag.Fresh(18001) &&
            !tag.Matches(32, 901, Target, 5000) && !tag.Matches(32, 900, Guid.NewGuid(), 5000),
            "feedback rejects target switch, expiry, PID reuse and different image");
        Check(AdaptivePolicy.KeyForPath(@"D:\BATCH\Worker.exe") == Target &&
            AdaptivePolicy.KeyForPath(@"C:\other\worker.exe") != Target, "opt-out normalized by absolute executable identity");
        string feedback = Dir(folder, "feedback");
        using (var engine = new BrainEngine(feedback))
        {
            engine.ReportStutter();
            engine.ReportStutter();
            var s = new Sample { ForegroundPid = SceneClassifier.Foreground() };
            engine.Tick(s, new BrainConfig());
            Check(s.Paused && s.NegativeFeedback == 1 && s.LearningTarget.Length == 0,
                "unattributed and duplicate feedback pauses without mislabelling a busy process");
        }
        using (var reload = new AdaptivePolicy(feedback, audit))
            Check(reload.Model.FeedbackCount == 1 && !reload.IsProtected(Target),
                "unattributed feedback persists only a counter, never a spurious opt-out");

        PlaybackChecks();
        ResetChecks(Dir(folder, "reset"), new BrainAudit(Dir(folder, "reset-audit")), x, sec);
    }

    private static void PlaybackChecks()
    {
        // Real creation-time check on this test process only. All playback evidence is synthetic.
        int pid = Environment.ProcessId;
        Assert(JobSafety.ReadCreationTime(pid, out long birth), "local test creation time");
        using var book = new ProcessBook();
        book.All[pid] = new JobRecord(pid, birth, "player.exe");
        var guard = new PlaybackGuard();
        var s = Timing(1000);
        s.PresentPid = 201;
        s.MediaPlayback = true;
        s.MediaPresenterPid = pid;
        s.ProtectedPids = [pid];
        s.MediaChain = 45;
        s.SecondaryPresenterVerified = true;
        s.MediaFps = 30;
        s.MediaP99 = 36;
        bool Read(long now, bool active = false)
        {
            s.ActivityStamp = now;
            book.RefreshActivity(s, now);
            return guard.Observe(s, book, now, active);
        }
        void Baseline()
        {
            guard.Clear();
            Read(1000); Read(2000); Read(3000);
            guard.Arm(3000);
        }
        var burst = new FastTelemetryPlane { MediaPresenterPid = pid, MediaChain = 45, MediaFps = 29, MediaP99 = 105 };
        Read(1000); Read(2000);
        guard.Arm(2000);
        Check(!guard.Armed && !guard.Fast(burst, 2100), "one or two playback observations are insufficient for rollback");
        Baseline();
        Check(guard.Armed && guard.Mixed && guard.Fast(burst, 3100),
            "three stable secondary playback observations allow release on a corroborated P99 burst");
        s.MediaP99 = 105;
        Check(Read(4000, true), "slow sample catches the same background playback degradation");
        s.MediaP99 = 36;
        foreach (string change in new[] { "fps", "paused", "missing", "pid", "chain", "stale" })
        {
            Baseline();
            var next = burst;
            if (change == "fps") next.MediaFps = 60;
            if (change == "paused") next.MediaFps = 0;
            if (change == "missing") next.MediaP99 = float.NaN;
            if (change == "pid") next.MediaPresenterPid++;
            if (change == "chain") next.MediaChain++;
            Check(!guard.Fast(next, change == "stale" ? 5000 : 3100) && !guard.Armed,
                "background playback has no transferable baseline after " + change);
        }
        s.SecondaryPresenterVerified = false;
        Baseline();
        Check(!guard.Armed, "unverified background process family cannot provide a baseline");
        s.SecondaryPresenterVerified = true;
        book.All[pid] = new JobRecord(pid, birth + 1, "player.exe");
        Baseline();
        Check(!guard.Armed, "reused presenter PID cannot arm against another creation time");
        book.All[pid] = new JobRecord(pid, birth, "player.exe");
        s.MediaP99 = 250;
        Baseline();
        Check(!guard.Armed, "already unstable playback cannot arm a relative degradation test");
        s.MediaP99 = 36;
        Baseline();
        s.MediaPlayback = false;
        Read(4000);
        bool held = guard.Mixed && !guard.Armed;
        Read(10999);
        held &= guard.Mixed;
        Read(11000);
        Check(held && !guard.Mixed, "a short playback gap cannot immediately enable stronger actions");
    }

    private static void ResetChecks(string reset, BrainAudit idleAudit, DecisionContext x, long sec)
    {
        string primary = Path.Combine(reset, "brain-model.bin");
        var trained = new AdaptiveModel();
        trained.Negative();
        for (int i = 0; i < 10; i++)
        {
            trained.Observe(LearningAction.Observe, x, .01, 1);
            trained.Observe(LearningAction.Yield, x, .4, 1);
            trained.Observe(LearningAction.Efficiency, x, .45, 1);
        }
        var protectedApp = trained.Ensure(Target, sec)!;
        protectedApp.YieldWins = protectedApp.EfficiencyWins = 10;
        protectedApp.MemoryRebounds = 2;
        protectedApp.CpuCooldown = sec + 3600;
        protectedApp.MemoryCooldown = sec + 7200;
        protectedApp.ExemptUntil = sec + 30 * 86400;
        Guid otherApp = Guid.NewGuid();
        trained.Ensure(otherApp, sec)!.YieldWins = 8;
        var beforeReset = trained.Export(sec);
        BrainFile.Replace(primary, beforeReset, true);
        for (int i = 0; i < 7; i++) BrainFile.Replace(primary + "." + i, beforeReset, true);
        var leases = new LeaseStore(reset);
        Assert(leases.Save([], []), "isolated empty recovery ledger");
        string journal = Path.Combine(reset, "smart-leases.wal");
        byte[] frozenJournal = File.ReadAllBytes(journal);
        using (var engine = new BrainEngine(reset))
        {
            engine.Undo();
            engine.ResetLearning();
            var s = new Sample { ForegroundPid = SceneClassifier.Foreground() };
            engine.Tick(s, new BrainConfig());
            Check(s.Paused && s.LearnedWindows == 0 && s.NegativeFeedback == 1 && s.LearningOutcome == "",
                "explicit reset immediately clears evidence while retaining current pause and feedback count");
        }
        bool Cleared(AdaptiveModel state) => state.Windows == 0 && state.FeedbackCount == 1 &&
            state.Samples(LearningAction.Observe) + state.Samples(LearningAction.Yield) + state.Samples(LearningAction.Efficiency) == 0 &&
            state.Find(otherApp) == null && state.Find(Target) is { YieldWins: 0, EfficiencyWins: 0, MemoryRebounds: 2 } retained &&
            retained.CpuCooldown == protectedApp.CpuCooldown && retained.MemoryCooldown == protectedApp.MemoryCooldown &&
            retained.ExemptUntil == protectedApp.ExemptUntil;
        bool allCopiesClean = Cleared(AdaptiveModel.Import(BrainFile.Read(primary), sec + 1));
        for (int i = 0; i < 7; i++)
            allCopiesClean &= Cleared(AdaptiveModel.Import(BrainFile.Read(primary + "." + i), sec + 1));
        Check(allCopiesClean && !File.Exists(primary + ".reset") && File.ReadAllBytes(journal).SequenceEqual(frozenJournal),
            "reset replaces all seven backups, retains safety records and leaves the unrelated recovery journal byte-identical");
        using (var trace = new BrainAudit(reset))
            Check(trace.History().Any(row => row.Rule == "LEARN_RESET"), "durable reset visible in audit after shutdown drain");
        File.WriteAllBytes(primary, [1, 2]);
        using (var restore = new ModelStore(reset))
            Check(Cleared(restore.Load(sec + 1)) && restore.Recovered, "a corrupted primary cannot resurrect pre-reset parameters");

        // Windows denies replacement while one backup is held open without sharing.
        // This deterministically cuts the seven-file operation after the durable marker.
        BrainFile.Replace(primary, beforeReset, true);
        BrainFile.Replace(primary + ".2", beforeReset, true);
        using (var held = new FileStream(primary + ".2", FileMode.Open, FileAccess.Read, FileShare.None))
        using (var interrupted = new AdaptivePolicy(reset, idleAudit))
            interrupted.ResetLearning(2000);
        Check(File.Exists(primary + ".reset") && AdaptiveModel.Import(BrainFile.Read(primary + ".2"), sec + 2).Windows > 0 &&
            idleAudit.History().Any(r => r.Rule == "LEARN_RESET_FAILED"), "interrupted reset reports failure and keeps a durable barrier");
        BrainFile.Replace(primary, beforeReset, true);
        using (var resume = new ModelStore(reset))
        {
            var fromMarker = resume.Load(sec + 2);
            Check(Cleared(fromMarker) && resume.Recovered, "reset marker outranks a stale primary and stale daily backup");
            resume.Enqueue(fromMarker.Export(sec + 2), sec + 2, true);
        }
        Check(!File.Exists(primary + ".reset") && Cleared(AdaptiveModel.Import(BrainFile.Read(primary + ".2"), sec + 2)),
            "first verified save after an interruption completes all replacements");
        File.WriteAllBytes(primary + ".reset", [1, 2, 3]);
        using (var badMarker = new AdaptivePolicy(reset, idleAudit))
        {
            badMarker.ResetLearning(3500);
            Check(badMarker.Invalid && badMarker.IsProtected(Target) && File.ReadAllBytes(primary + ".reset").Length == 3,
                "unverifiable reset cannot silently drop user exclusions or fall back to an old model");
        }
    }
}
