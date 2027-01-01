#nullable enable
using System.Diagnostics;
using System.Reflection;
namespace Pulse;

// Pure, deterministic replays shared by the local 4.2.0 and current source builds.
internal static partial class Test
{
    private static bool extended;
    private static int Trials => extended ? 16000 : 2000;
    private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo PathInfo = typeof(JobRecord).GetField("path", Flags)!;
    private static readonly FieldInfo RoleInfo = typeof(JobRecord).GetField("nonRenderer", Flags)!;
    private static JobRecord FakeLeaf(int slot, long birth, string name = "cl.exe", int parent = 900001)
    {
        // Synthetic fixture only. The probe calls candidate selection and window scoring,
        // never Prepare, Tick, Apply, Restore, a governor, or a real process mutation.
        var row = new JobRecord(900020 + slot, birth, name)
        { HasValidCpuDelta = true, HardFaultsPerSec = 0, Parent = parent };
        PathInfo.SetValue(row, @"D:\SyntheticBuild\" + name);
        RoleInfo.SetValue(row, true);
        return row;
    }
#if CANDIDATE
    // Exercise the clocks used by the real sampler. These checks stop before
    // opening a process or invoking an actuator. An affirmative role value is a
    // fixture, never evidence that a live user's program would pass that probe.
    private static void CadenceChecks()
    {
        foreach (var (scenario, expected) in new (string, int)[] {
            ("vc", 4), ("ilc", 4), ("dotnet", 14), ("playback", 6),
            ("missedScan", 6), ("oldCapture", 6), ("chainChange", 6),
            ("audio", 15), ("recordingParent", 15), ("activityLost", 0),
            ("interactiveParent", 0), ("recentFocus", 0), ("protected", 0),
            ("wrongPath", 0), ("roleUnknown", 0), ("gameLibrary", 0), ("parentReused", 0) })
        {
            using var book = new ProcessBook();
            typeof(ProcessBook).GetProperty("Ready", Flags)!.SetValue(book, true);
            typeof(ProcessBook).GetProperty("ForegroundKnown", Flags)!.SetValue(book, true);
            bool media = scenario == "playback";
            var id = TestContext with { Game = !media, Media = media };
            book.All[id.Pid] = new JobRecord(id.Pid, id.Birth, media ? "mpv.exe" : "cs2.exe");
            book.All[id.Presenter] = new JobRecord(id.Presenter, id.PresenterBirth, "presenter.exe") { Parent = id.Pid };
            var parent = new JobRecord(900001, scenario == "parentReused" ? 1001 : 500, "MSBuild.exe") { Parent = 900002 };
            book.All[parent.Id] = parent;
            book.All[900002] = new JobRecord(900002, 5, "explorer.exe");
            var leaf = FakeLeaf(0, 1000, scenario switch { "ilc" => "ilc.exe", "dotnet" => "dotnet.exe", _ => "cl.exe" });
            var path = scenario switch
            {
                "ilc" => @"E:\build\packages\runtime.win-x64.microsoft.dotnet.ilcompiler\8.0.0\tools\ilc.exe",
                "dotnet" => @"C:\Program Files\dotnet\dotnet.exe",
                "wrongPath" => @"D:\build\other.exe",
                "gameLibrary" => @"D:\SteamApps\common\game\cl.exe",
                _ => @"E:\build\vc\Contents\VC\Tools\MSVC\14.40\bin\Hostx64\x64\cl.exe"
            };
            PathInfo.SetValue(leaf, path);
            RoleInfo.SetValue(leaf, scenario != "roleUnknown");
            book.All[leaf.Id] = leaf;
            if (scenario == "recentFocus") book.ObserveForeground(leaf.Id, leaf.Birth, 950);
            if (scenario == "interactiveParent") book.ObserveForeground(parent.Id, parent.Birth, 950);
            var batches = new WorkerBatches();
            var gate = new SustainedPressure();
            int lastScan = 0, pass = 0, first = 0;
            double prior = double.NaN;
            for (int t = 1; t <= 16; t++)
            {
                int now = scenario == "missedScan" && t == 3 ? 2770 : t * 1000;
                var s = Timing(now);
                s.Cpu = 21;
                s.CpuStamp = 0;
                s.CpuTemp = double.NaN;
                s.GameForeground = !media;
                s.MediaForeground = s.MediaPlayback = media;
                s.PhiStutter = media ? .05 : 0;
                if (media)
                {
                    s.Fps = 30; s.P50 = 1000d / 30; s.P95 = 36; s.P99 = 180;
                    s.FrameCount = 87; s.Low = double.NaN; s.PCore = 60;
                }
                if (scenario == "audio" && t == 1) s.AudioPids = [leaf.Id];
                if (scenario == "recordingParent" && t == 1) s.EncodePids = [parent.Id];
                if (scenario == "activityLost") s.ActivityStamp = 0;
                if (scenario == "protected") s.ProtectedPids = [leaf.Id];
                s.FrameEpoch = id.Epoch;
                s.FrameChain = id.Chain;
                s.PresentPid = id.Presenter;
                int age = scenario == "oldCapture" && t == 3 ? 670 : 80;
                s.FrameSampleQpc = (now - age) * Stopwatch.Frequency / 1000;
                s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 1000;
                var fast = new FastTelemetryPlane { ForegroundFrames = 1, Evidence = s.Evidence,
                    DominantSwapChain = scenario == "chainChange" && t == 3 ? id.Chain + 1 : id.Chain,
                    PresenterPid = id.Presenter };
                fast.Header.ForegroundEpoch = id.Epoch;
                fast.Header.ForegroundPid = id.Pid;
                s.FrameTimingExpired = !FrameStamp.FreshAt(s, now * Stopwatch.Frequency / 1000);
                s.InvalidContext = !BrainEngine.SameFrameSource(s, fast);
                Assert(!ThermalPolicy.ValidPackage(s, 100000L + now) &&
                    BrainEngine.InitialAuthority(false, false, false, true) == AuthorityState.Active,
                    "missing sensor must neither authorize heat writes nor block CPU policy");
                bool scan = lastScan == 0 || now - lastScan >= BrainEngine.ProcessCadence(s, prior, false, true, false);
                if (scan)
                {
                    long cpu = now * 9000L; // 0.9 core, first delta not yet available
                    double divisor = lastScan == 0 ? 0 : (now - lastScan) * 10000d;
                    leaf.HasValidCpuDelta = ProcessBook.ComparableCpu(leaf.Pass, ++pass, divisor, leaf.CpuTicks, cpu);
                    leaf.Cores = leaf.HasValidCpuDelta ? (cpu - leaf.CpuTicks) / divisor : 0;
                    leaf.CpuTicks = cpu;
                    leaf.Pass = pass;
                    if (leaf.Cores >= .8 && leaf.BusySince < 0) leaf.BusySince = now;
                    lastScan = now;
                }
                book.RefreshActivity(s, now);
                s.ProcessScanStamp = lastScan;
                if (!scan) continue;
                s.WorkerCores = prior = !leaf.HasValidCpuDelta ? double.NaN :
                    !leaf.MediaProtected && !leaf.Visible && (leaf.Worker || leaf.HeavyBackground) ? leaf.Cores : 0;
                bool eligible = book.ActivityCurrent && HybridJobScheduler.PermitBatch(s, 1, ThermalStage.Normal, false);
                bool ready = gate.Update(s, id, now, eligible, false);
                batches.Find(book, s, [], now, gate, id, true);
                if (t == 2 && scenario is "audio" or "recordingParent" or "wrongPath" or "roleUnknown")
                    Assert(batches.GuardReason.Length > 0, "silent exclusion: " + scenario);
                if (!ready || batches.Candidates.Count == 0 ||
                    !HybridJobScheduler.PermitBatch(s, batches.Risk, ThermalStage.Normal, false)) continue;
                first = t;
                break;
            }
            Assert(first == expected, $"clock/role gate for {scenario}, expected {expected}, got {first}");
        }
    }
    private static void JournalCapacity(int count, bool independent, bool resting, int expected)
    {
        using var book = new ProcessBook();
        typeof(ProcessBook).GetProperty("Ready", Flags)!.SetValue(book, true);
        typeof(ProcessBook).GetProperty("ForegroundKnown", Flags)!.SetValue(book, true);
        book.All[157] = new JobRecord(157, 100000, "cs2.exe");
        book.All[900001] = new JobRecord(900001, 10, "MSBuild.exe") { Parent = 900002 };
        book.All[900002] = new JobRecord(900002, 1, "explorer.exe");
        for (int k = 0; k < count; k++)
        {
            var item = FakeLeaf(k, 1000 + k);
            item.Cores = .11;
            if (resting) (item.RetryAfterRelease ??= new()).Start(TestContext.Epoch, 0, false);
            book.All[item.Id] = item;
        }
        if (independent)
        {
            var other = FakeLeaf(110, 5000, "clang.exe", 900002);
            other.Cores = .90;
            book.All[other.Id] = other;
        }
        var gate = new SustainedPressure();
        var batches = new WorkerBatches();
        for (int t = 1; t <= 3; t++)
        {
            var s = Timing(t * 1000);
            s.PhiStutter = 0;
            s.WorkerCores = count * .11 + (independent ? .90 : 0);
            book.RefreshActivity(s, s.ActivityStamp);
            gate.Update(s, TestContext, s.ActivityStamp, true, false);
            batches.Find(book, s, [], s.ActivityStamp, gate, TestContext, true);
        }
        Assert(batches.Candidates.Count == expected && (expected != 1 || batches.Candidates[0].Name == "clang.exe") &&
            batches.Oversized == (count > LeaseStore.Limit) && (!resting || batches.RestReason.Length > 0),
            $"journal capacity or per-worker pause blocked a valid alternative ({count}, {independent}, {resting})");
    }
#endif
    private static void CompareBatches()
    {
        var seed = new Random(21376);
        using var book = new ProcessBook();
        typeof(ProcessBook).GetProperty("Ready", Flags)!.SetValue(book, true);
        typeof(ProcessBook).GetProperty("ForegroundKnown", Flags)!.SetValue(book, true);
        foreach (string scenario in new[] { "steady", "split", "replaced", "bridged", "newSiblings", "late", "under", "visible", "mixedParent", "interpreter", "irregular" })
        {
            int admitted = 0, young = 0;
            long totalMs = 0;
            for (int trial = 0; trial < Trials; trial++)
            {
                var gate = new SustainedPressure();
                var batches = new WorkerBatches();
                book.All.Clear();
                book.All[157] = new JobRecord(157, 100000, "game.exe");
                book.All[900001] = new JobRecord(900001, 1, "explorer.exe");
                book.All[900002] = new JobRecord(900002, 1, "explorer.exe");
                int n = scenario switch
                {
                    "split" or "mixedParent" or "interpreter" or "irregular" => 4,
                    "bridged" or "newSiblings" => 2,
                    _ => 1
                };
                for (int k = 0; k < n; k++)
                    book.All[900020 + k] = FakeLeaf(k, 1000 + k, scenario == "interpreter" ? "python.exe" : "cl.exe",
                        scenario == "mixedParent" && k > 1 ? 900002 : 900001);
                int now = 0, first = 0;
                bool fired = false, newOne = false;
                double phase = seed.NextDouble() * 6;
                for (int tick = 0; tick < 8; tick++)
                {
                    now += seed.Next(875, 1176);
                    if (tick == 0) first = now;
                    var s = Timing(now);
                    s.PhiStutter = scenario == "late" ? .06 : 0;
                    s.PCore = 69 + seed.NextDouble() * 21;
                    if (scenario == "visible") s.VisiblePids = [900020];
                    s.WorkerCores = 0;
                    for (int k = 0; k < n; k++)
                    {
                        if (scenario == "replaced" || k == 1 && scenario is ("bridged" or "newSiblings"))
                            book.All[900020 + k] = FakeLeaf(k, 50000 + tick);
                        var row = book.All[900020 + k];
                        double u = seed.NextDouble();
                        row.Cores = scenario switch
                        {
                            "split" or "mixedParent" or "interpreter" => .225 + .10 * u,
                            "bridged" when k == 0 => tick % 2 == 0 ? .40 + .1 * u : .88 + .15 * u,
                            "late" when tick < 5 => 0,
                            "under" => .57 + .21 * u,
                            "irregular" => .31 + .15 * Math.Sin(phase + tick + k) + .02 * u,
                            _ => .90 + .4 * u
                        };
                        s.WorkerCores += row.Cores;
                    }
                    book.RefreshActivity(s, now);
                    bool ready = gate.Update(s, TestContext, now, HybridJobScheduler.PermitBatch(s, 1, ThermalStage.Normal, false), false);
#if CANDIDATE
                    batches.Find(book, s, [], now, gate, TestContext, true);
#else
                    batches.Find(book, s, [], now);
#endif
                    if (ready && batches.Candidates.Count != 0 && HybridJobScheduler.PermitBatch(s, batches.Risk, ThermalStage.Normal, false))
                    {
                        if (!fired) totalMs += now - first;
                        fired = true;
                        newOne |= batches.Candidates.Any(item => item.Birth >= 50000);
                    }
                }
                if (fired) admitted++;
                if (newOne) young++;
            }
            if (scenario is "under" or "visible" or "mixedParent" or "interpreter")
                Assert(admitted == 0, "ineligible batch admitted: " + scenario);
            if (scenario == "steady") Assert(admitted == Trials, "stable batch missed");
#if CANDIDATE
            if (scenario is "split" or "irregular" or "newSiblings")
                Assert(admitted == Trials, "stable cohort missed: " + scenario);
            if (scenario is "replaced" or "bridged" or "late")
                Assert(admitted == 0, "borrowed dwell time: " + scenario);
            Assert(young == 0, "newcomer bundled into an established group");
#endif
            string elapsed = admitted > 0 ? (totalMs / (double)admitted).ToString("F1") : "";
            Console.WriteLine($"batch,{scenario},{Trials},{admitted},{young},{elapsed},,,");
        }
    }
    private static void CompareEffects()
    {
        var seed = new Random(extended ? 630173 : 37979);
        foreach (string scenario in new[] { "clear", "overlap", "capUp", "gpu", "lowEarly", "lowLate", "worse", "quiet", "noisyGain", "noisyZero", "edgeNoise", "jitterGain", "jitterZero" })
        {
            int positive = 0, negative = 0, trained = 0;
            for (int trial = 0; trial < Trials; trial++)
            {
                var window = new LearningWindow();
                double mild = 1.14 + seed.NextDouble() * .19;
                double decline = .33 + seed.NextDouble() * .10;
                double cap = seed.Next(116, 241);
                for (int t = 1; t <= 15; t++)
                {
                    var s = Timing(t * 1000);
                    double noise = seed.NextDouble() * 2 - 1;
                    double tail = 12 * (1 + noise * .005);
                    if (scenario == "overlap") tail = t is >= 2 and <= 4 ? 12 * mild : 12;
                    if (t > 5)
                    {
                        if (scenario is "clear" or "gpu") tail *= .85;
                        if (scenario is "lowEarly" or "lowLate") tail *= .925;
                        if (scenario == "worse") tail *= 1.16;
                    }
                    if (scenario == "capUp" && t > 5)
                    {
                        s.Fps = cap;
                        s.P50 = 1000 / cap;
                        s.P95 = s.P50 * 1.02;
                        tail = s.P50 * 1.04;
                    }
                    if (scenario == "gpu" && t > 6) s.Gpu += 30;
                    if (scenario == "lowEarly" && t is >= 8 and < 15 ||
                        scenario == "lowLate" && t == 15) s.WorkerCores *= 1 - decline;
                    if (scenario is "noisyGain" or "noisyZero" or "edgeNoise" or "jitterGain" or "jitterZero")
                    {
                        double gain = extended ? .04 + .12 * (trial % 23) / 22 : .09;
                        double amplitude = extended ? .025 + .055 * ((trial / 23) % 13) / 12 : .04;
                        double delta = scenario is "noisyGain" or "jitterGain" ? gain : 0;
                        tail = 12 * (t <= 5 ? 1 : 1 - delta) * (1 + amplitude * noise);
                        if (scenario == "edgeNoise" && t <= 3) tail *= extended ? 1 + (mild - 1) * .65 : mild;
                        if (scenario is "jitterGain" or "jitterZero")
                        {
                            s.FrameSampleQpc = (t * 1000 - seed.Next(0, 601)) * Stopwatch.Frequency / 1000;
                            s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 10000;
                        }
                    }
                    s.P99 = tail;
                    s.Low = 1000 / tail;
                    var load = t <= 5 ? default : Heavy with { Cores = s.WorkerCores };
                    bool result = window.Tick(s, TestContext, load, s.ActivityStamp, true, out var r);
                    if (t == 5 && !window.Begin(LearningAction.Yield, s, TestContext, Heavy, s.ActivityStamp))
                    {
                        Assert(extended && scenario == "edgeNoise", "unexpected baseline rejection");
                        break;
                    }
                    if (!result || r.Action == LearningAction.Observe) continue;
                    trained++;
                    if (r.Weight >= .50 && r.Reward > .04) positive++;
                    if (r.Reward <= -.08) negative++;
                }
            }
            if (scenario == "clear") Assert(positive == Trials, "unambiguous gains missed");
            if (scenario == "worse") Assert(negative == Trials, "unambiguous regressions missed");
#if CANDIDATE
            if (scenario is "overlap" or "capUp" or "gpu" or "lowEarly")
                Assert(positive == 0, "misleading gain credited: " + scenario);
            if (scenario == "lowLate") Assert(positive == Trials, "single late CPU dip dominated score");
#endif
            Console.WriteLine($"effect,{scenario},{Trials},,,,{positive},{negative},{trained}");
        }
    }
    private static int Comparison(string[] args)
    {
        extended = args is ["--extended"];
        Assert(extended || args.Length == 0, "expected no arguments or --extended");
#if CANDIDATE
        CadenceChecks();
        JournalCapacity(64, true, false, 64);
        JournalCapacity(65, true, false, 1);
        JournalCapacity(65, false, false, 0);
        JournalCapacity(64, true, true, 1);
#endif
        Console.WriteLine("kind,scenario,trials,admitted,withNewcomer,meanAdmissionMs,positive,negative,scored");
        CompareBatches();
        CompareEffects();
        return 0;
    }
}
