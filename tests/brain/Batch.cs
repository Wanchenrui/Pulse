#nullable enable
using System.Diagnostics;
using System.Text;

namespace Pulse;

internal static partial class Test
{
    private const string PythonBroker = """
import os,sys,time,subprocess,pathlib
folder=pathlib.Path(sys.argv[1])
stop=folder/"stop"
deadline=time.monotonic()+20
payload='''
import sys,time,pathlib,ctypes,os
stop=pathlib.Path(sys.argv[1])
until=float(sys.argv[2])
processor=ctypes.WinDLL("kernel32").GetCurrentProcessorNumber
measurements=stop.parent/("cpu-"+str(os.getpid())+".bin")
while time.monotonic()<until and not stop.exists():
    end=time.perf_counter()+.052
    while time.perf_counter()<end:
        pass
    with measurements.open("ab") as f: f.write(bytes([processor()]))
    time.sleep(.03)
'''
procs=[]
try:
    for i in range(8):
        p=subprocess.Popen([sys.executable,"-B","-I","-S","-c",payload,str(stop),str(deadline)],creationflags=subprocess.CREATE_NO_WINDOW)
        procs.append(p)
    (folder/"ready").write_text(str(os.getpid()),encoding="ascii")
    while time.monotonic()<deadline and not stop.exists():
        time.sleep(.04)
finally:
    stop.touch()
    for p in procs: p.wait(timeout=2)
""";

    private static string Interpreter()
    {
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python");
        if (Directory.Exists(home))
            foreach (string folder in Directory.GetDirectories(home, "Python3*").OrderDescending())
            {
                string path = Path.Combine(folder, "python.exe");
                if (File.Exists(path) && JobSafety.AllowedImage(path)) return path;
            }
        throw new InvalidOperationException("Install a user-local Python 3 under Programs\\Python to run the optional test.");
    }

    private static Process Start(string path, string[] args, bool capture)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = capture };
        if (capture) info.StandardOutputEncoding = Encoding.UTF8;
        foreach (string a in args) info.ArgumentList.Add(a);
        return Process.Start(info) ?? throw new InvalidOperationException("Helper failed to start");
    }

    private static void Guard(HwInfoCollector sensor, HwInfoShared shared)
    {
        var s = new Sample();
        sensor.Read(s, Environment.TickCount64);
        shared.Read(s, Environment.TickCount64);
        if (s.CpuStamp == 0)
        {
            Thread.Sleep(40);
            s = new Sample();
            sensor.Read(s, Environment.TickCount64);
            shared.Read(s, Environment.TickCount64);
        }
        Assert(ThermalPolicy.ValidPackage(s, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) && s.CpuTemp < 78 && !s.Throttled,
            "Batch test stopped: trusted package temperature must stay below 78 C.");
    }

    private static int RunBatch()
    {
        Assert(JobNative.EfficiencySets().Length > 0, "No separate efficiency class detected.");
        var sensor = new HwInfoCollector();
        var shared = new HwInfoShared();
        Guard(sensor, shared);
        string id = Guid.NewGuid().ToString("N"), folder = Session(id);
        Directory.CreateDirectory(folder);
        var initial = new WindowsHeatPlans().Active();
        Console.WriteLine("Only the eight disposable children of this test can be targets.");
        using var broker = Start(Interpreter(), ["-I", "-S", "-B", "-c", PythonBroker, folder], false);
        try
        {
            var sw = Stopwatch.StartNew();
            string ready = Path.Combine(folder, "ready");
            while (!File.Exists(ready) && sw.Elapsed.TotalSeconds < 3 && !broker.HasExited) Thread.Sleep(25);
            Thread.Sleep(150);
            Assert(File.Exists(ready) && File.ReadAllText(ready) == broker.Id.ToString(), "Unexpected broker identity");
            foreach (string stage in new[] { "crash", "recover", "manual", "feedback" })
            {
                Guard(sensor, shared);
                Console.WriteLine("Stage: " + stage);
                using var helper = Start(Environment.ProcessPath!, ["--helper", id, stage], true);
                Task<string> output = helper.StandardOutput.ReadToEndAsync();
                try
                {
                    while (!helper.WaitForExit(250))
                    {
                        Guard(sensor, shared);
                        Assert(!broker.HasExited && sw.Elapsed.TotalSeconds < 18, "Test expired");
                    }
                }
                finally
                {
                    if (helper.HasExited) Console.Write(output.GetAwaiter().GetResult());
                }
                Assert(helper.ExitCode == (stage == "crash" ? 73 : 0), "Stage failed: " + stage);
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(folder, "stop"), "");
            Check(broker.WaitForExit(5000) && broker.ExitCode == 0, "all eight workers and broker exited");
        }
        Check(new WindowsHeatPlans().Active() == initial, "actual power selection unchanged");
        return 0;
    }

    private static int TestBatch(string id, string stage)
    {
        string folder = Session(id);
        string ready = Path.Combine(folder, "ready");
        Assert(File.Exists(ready) && !File.Exists(Path.Combine(folder, "stop")), "Run is not active");
        int broker = int.Parse(File.ReadAllText(ready));
        using var book = new ProcessBook();
        var s = new Sample
        {
            ForegroundPid = SceneClassifier.Foreground(),
            ForegroundFrames = true, GameForeground = true, FrameCount = 200, PCore = 75,
            Low = 200, Fps = 220, P50 = 4.5, P95 = 5, P99 = 6,
            ActivityStamp = Environment.TickCount64,
            Scene = "Competitive",
            SceneReason = "Synthetic foreground",
            CpuTemp = 50,
            CpuStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        Assert(book.Update(s, Environment.TickCount64), "process snapshot");
        var self = book.All[Environment.ProcessId];
        Assert(book.TryParent(self, out var runner) && runner.ImagePath() == self.ImagePath()
            && runner.ImagePath().Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase), "Helper must be launched by its own test runner");
        var parent = book.All[broker];
        Assert(parent.Parent == runner.Id && parent.Birth >= runner.Birth && parent.IsPython &&
            parent.ImagePath().Equals(Interpreter(), StringComparison.OrdinalIgnoreCase), "Broker must be the runner's own child");
        var targets = book.All.Values.Where(row => row.Parent == broker && row.IsPython && row.Birth >= parent.Birth &&
            row.ImagePath().Equals(parent.ImagePath(), StringComparison.OrdinalIgnoreCase)).ToDictionary(row => row.Id, row => row.Birth);
        Assert(targets.Count == 8, "Only exactly eight Python children are supported");

        void Collect()
        {
            s.ActivityStamp = Environment.TickCount64;
            Assert(book.Update(s, Environment.TickCount64) && !File.Exists(Path.Combine(folder, "stop")), "Fresh test snapshot");
            Assert(book.All[runner.Id].Birth == runner.Birth && book.All[broker].Birth == parent.Birth, "Original harness and broker still present");
            foreach (var pair in targets)
            {
                var job = book.All[pair.Key];
                Assert(job.Parent == broker && job.Birth == pair.Value && job.IsPython && job.ImagePath() == parent.ImagePath(), "Child changed since launch");
            }
            foreach (int pid in book.All.Keys.ToArray())
                if (!targets.ContainsKey(pid) && pid != broker && pid != s.ForegroundPid) book.All.Remove(pid);
            Assert(book.All.Count == 10 && !targets.ContainsKey(s.ForegroundPid), "Foreground changed or unavailable");
        }
        Collect();
        var sets = JobNative.EfficiencySets(out ulong eMask);
        (int onE, int n) Observe()
        {
            int n = 0, onE = 0;
            foreach (int pid in targets.Keys)
            {
                using var file = new FileStream(Path.Combine(folder, "cpu-" + pid + ".bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                for (int x = file.ReadByte(); x >= 0; x = file.ReadByte())
                {
                    Assert(x < 64, "Unexpected CPU index");
                    n++;
                    if ((eMask & (1UL << x)) != 0) onE++;
                }
            }
            return (onE, n);
        }
        var store = new LeaseStore(folder);
        var entries = new List<JobLease>();
        Assert(store.Load(entries), "Cannot read isolated v3 WAL");
        Assert(entries.All(l => targets.TryGetValue(l.Pid, out long born) && l.Birth == born && l.Path == parent.ImagePath()), "Unknown WAL target");
        if (stage == "recover")
            Check(entries.Count == 8 && entries.All(l => l.Flags == JobChange.Priority && JobNative.Inspect(l) == JobResult.Ok),
                "8 priority-only cold-start leases still active after abrupt helper exit");
        else Assert(entries.Count == 0, "Expected an empty batch journal");

        var audit = new BrainAudit(folder);
        using var scheduler = new HybridJobScheduler(folder, audit);
        // Zero constructor mutations: authorized recovery happens explicitly.
        if (stage == "recover")
        {
            Check(scheduler.Count == 8, "constructor loaded 8 leases without mutating OS");
            scheduler.RecoverStartupLeases();
        }
        void Defaults()
        {
            Assert(targets.Keys.All(pid => JobNative.Prepare(book.All[pid], sets, 0)?.Flags == JobChange.All),
                "Expected five default fields on each worker");
            Check(scheduler.Count == 0 && store.Load(entries = new()) && entries.Count == 0, "8 original states and empty v3 WAL verified");
        }
        Defaults();
        if (stage == "recover") return 0;
        try
        {
            for (int k = 0; k < 6 && scheduler.Count == 0; k++)
            {
                Thread.Sleep(1000);
                Collect();
                Console.WriteLine($"    {targets.Keys.Sum(pid => book.All[pid].Cores):F2} background cores");
                Assert(SceneClassifier.Foreground() == s.ForegroundPid, "Foreground changed; rerun this short test without switching windows.");
                scheduler.Tick(s, book, Environment.TickCount64, [], "Synthetic gameplay", false, true, false);
            }
            bool loadedOk = store.Load(entries = new());
            Check(scheduler.Count == 8 && loadedOk && entries.Count == 8 &&
                entries.All(l => targets.ContainsKey(l.Pid) && l.Flags == JobChange.Priority && l.CpuSets.Length == 0
                    && JobNative.Inspect(l) == JobResult.Ok),
                "8 verified cold-start hints, no CPU sets, power, memory or I/O changes");
            var probe = entries[0];
            probe.Birth++;
            Check(JobNative.Inspect(probe) == JobResult.Gone && JobNative.Restore(probe) == JobResult.Gone, "wrong creation time rejected before restore");
            probe.Birth--;
            string image = probe.Path;
            probe.Path = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(image)!)!, "PythonOutsideTest", "python.exe");
            Check(JobNative.Restore(probe) == JobResult.Gone, "mismatched image rejected before restore");
            probe.Path = image;
            Check(JobNative.Inspect(probe) == JobResult.Ok, "refused recovery left all worker hints intact");
            if (stage == "crash")
            {
                Thread.Sleep(100);
                var prior = Observe();
                Thread.Sleep(850);
                var after = Observe();
                Check(after.n >= prior.n + 24, "current processor samples obtained from all test workers");
                Console.WriteLine($"    E-class observations during lease: {after.onE - prior.onE}/{after.n - prior.n} (samples, not an exclusivity guarantee)");
                Console.WriteLine("Abrupt test-helper exit before Dispose");
                Console.Out.Flush();
                Environment.Exit(73);
            }
            // The fast priority-only path can finish in under 100 ms. A zero-interval
            // system process snapshot has no CPU delta and must never be treated as valid.
            Thread.Sleep(180);
            Collect();
            long t = Environment.TickCount64;
            foreach (int pid in targets.Keys)
            {
                Assert(book.All[pid].HasValidCpuDelta, "manual and feedback cases need a current CPU delta");
                book.All[pid].Cores = .6;
            }
            if (stage == "manual")
            {
                probe.OwnedMask = JobChange.Priority;
                probe.PendingMask = JobChange.None;
                Check(JobNative.Restore(probe) == JobResult.Ok, "simulated manual priority override");
                scheduler.Tick(s, book, t + 1000, [], "Manual priority test", false, true, false);
                scheduler.Tick(s, book, t + 2000, [], "Manual priority test", false, true, false);
                Check(scheduler.Count == 7 && JobNative.Prepare(book.All[probe.Pid], sets, t)?.Flags == JobChange.All,
                    "manual process choice prevents re-acquisition and restores remaining fields");
                scheduler.Tick(s, book, t + 3000, ["python.exe"], "Exemption test", false, true, false);
                Check(scheduler.Count == 0, "exemption releases all remaining leases");
                Defaults();
                return 0;
            }
            foreach (bool protect in new[] { false, true })
            {
                string directory = Path.Combine(folder, protect ? "protection" : "negative");
                Directory.CreateDirectory(directory);
                var feedbackAudit = new BrainAudit(directory);
                Guid key = book.All[entries[0].Pid].ImageKey;
                using (var lesson = new AdaptivePolicy(directory, feedbackAudit))
                {
                    long birth = book.All[s.ForegroundPid].Birth;
                    lesson.Track(s, scheduler.ActiveLeases, book, 3, birth, t, true);
                    lesson.Describe(s, t + 1600, false, false, "");
                    Check(s.LearningTargetId == "", "one sample alone cannot establish a visible target");
                    lesson.Track(s, scheduler.ActiveLeases, book, 3, birth, t + 1700, true);
                    lesson.Describe(s, t + 1700, false, false, "");
                    string handle = s.LearningTargetId;
                    Check(handle.Length == 32 && s.LearningTarget == "python.exe", "stable target has an opaque UI episode handle");
                    if (protect)
                    {
                        var changed = new List<JobLease> { scheduler.ActiveLeases[1] };
                        lesson.Track(s, changed, book, 3, birth, t + 1800, true);
                        lesson.Track(s, changed, book, 3, birth, t + 3500, true);
                        lesson.Describe(s, t + 3500, false, false, "");
                        Check(s.LearningTargetId.Length == 32 && s.LearningTargetId != handle &&
                            !lesson.Feedback(book, 3, t + 3510, true, handle) &&
                            !lesson.Feedback(book, 3, t + 3520, true) && !lesson.IsProtected(key),
                            "queued stale click and missing handle cannot protect a same-name replacement process");
                        handle = s.LearningTargetId;
                    }
                    Check(lesson.Feedback(book, 3, t + 3600, protect, handle), "verified feedback on owned worker, protection=" + protect);
                    Check(!lesson.Feedback(book, 3, t + 5000, true, handle), "consumed UI handle cannot be replayed");
                }
                using (var saved = new AdaptivePolicy(directory, feedbackAudit))
                    Check(saved.IsProtected(key) && saved.Model.Find(key)!.ExemptUntil >=
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (protect ? 30 : 1) * 86400 - 2,
                        "verified target cooldown survives restart, protection=" + protect);
            }
            s.Low = 201;
            scheduler.Tick(s, book, t + 10000, [], "Synthetic stable frame input", false, true, false);
            Check(scheduler.Count == 8, "simulated T+10 stable");
            s.Low = 149;
            scheduler.Tick(s, book, t + 15000, [], "Synthetic 1% low drop", false, true, false);
            Check(scheduler.Count == 0 && !new AutoQuarantine(folder).IsQuarantined24h("python.exe"),
                "1st simulated regression rolls back 8 workers into 5-min cooldown (not premature 24h quarantine)");
            Defaults();

            // Keep only one of the verified, disposable children. The pressure trace and timestamps
            // below are synthetic. The priority change, verification and restoration are real.
            string single = Path.Combine(folder, "single-worker");
            Directory.CreateDirectory(single);
            int one = targets.Keys.First();
            foreach (int other in targets.Keys) if (other != one) book.All.Remove(other);
            var target = book.All[one];
            target.Cores = 1.1;
            var playback = Timing(t);
            playback.ForegroundPid = s.ForegroundPid;
            playback.GameForeground = false;
            playback.MediaPlayback = playback.MediaForeground = true;
            playback.Scene = "Media";
            playback.WorkerCores = 1.1;
            var actual = new BrainConfig { DryRun = false };
            using var singleAudit = new BrainAudit(single);
            using (var small = new HybridJobScheduler(single, singleAudit))
            {
                book.Learning = small.Learning;
                void Playback(int frame)
                {
                    Assert(!File.Exists(Path.Combine(folder, "stop")) && SceneClassifier.Foreground() == s.ForegroundPid,
                        "Single worker validation interrupted by foreground change or test timeout");
                    long now = t + frame * 1000L;
                    MediaTrace(playback, 180, frame, 3, 5, 7);
                    playback.ActivityStamp = now;
                    book.RefreshActivity(playback, now);
                    small.Tick(playback, book, now, actual, "Synthetic playback", false, true, false,
                        ThermalStage.Normal, 1, 3, book.All[s.ForegroundPid].Birth, null);
                }
                for (int i = 0; i <= 7; i++) Playback(i);
                Check(small.Count == 0, "overlapping slow-frame evidence alone cannot change a worker");
                Playback(8);
                Check(small.Count == 1 && small.ActiveLeases[0].Pid == one && small.ActiveLeases[0].Flags == JobChange.Priority &&
                    JobNative.Inspect(small.ActiveLeases[0]) == JobResult.Ok,
                    "single verified child receives only a priority hint for sustained synthetic 24 FPS media contention");
                for (int i = 9; i <= 18; i++) Playback(i);
                Check(small.Count == 1 && small.Learning.Model.Samples(LearningAction.Yield) == 1 &&
                    small.Learning.Model.Find(target.ImageKey)?.YieldWins == 1,
                    "single worker plus synthetic P99 improvement feeds one measured before/after comparison");
                playback.AudioPids = [one];
                Playback(19);
                Check(small.Count == 0 && JobNative.Prepare(target, sets, t)?.Flags == JobChange.All,
                    "new audio attribution revokes the active hint and restores the child's original values");
                book.Learning = null;
            }
            using var restored = new AdaptivePolicy(single, singleAudit);
            Check(restored.Model.Find(target.ImageKey)?.YieldWins == 1, "single-target result survives release and model reload");

            // An independently seeded policy can exercise the strong branch without repeatedly
            // disturbing the desktop to collect synthetic trials. The only writable PID remains
            // the very same verified disposable child. Never enable Job membership.
            string experiment = Path.Combine(folder, "efficiency-trial");
            Directory.CreateDirectory(experiment);
            using var trialAudit = new BrainAudit(experiment);
            using (var trial = new HybridJobScheduler(experiment, trialAudit))
            {
                book.Learning = trial.Learning;
                target.HardFaultsPerSec = 0;
                var game = Timing(t);
                game.ForegroundPid = s.ForegroundPid;
                game.WorkerCores = target.Cores;
                var features = DecisionContext.From(game, game.WorkerCores);
                var trained = trial.Learning.Model;
                for (int i = 0; i < 40; i++)
                {
                    trained.Observe(LearningAction.Observe, features, .01, 1);
                    trained.Observe(LearningAction.Yield, features, .34, .95);
                }
                trained.Ensure(target.ImageKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds())!.YieldWins = 5;
                long fgBirth = book.All[s.ForegroundPid].Birth;
                void AcquireTrial(long start)
                {
                    // A new strong trial needs a clean, independently observed baseline.
                    // Confirm release early enough for pre-release frames to expire.
                    Assert(!File.Exists(Path.Combine(folder, "stop")) && SceneClassifier.Foreground() == game.ForegroundPid,
                        "Efficiency baseline interrupted by foreground change or test timeout");
                    var settled = Timing(start - 7000);
                    settled.ForegroundPid = game.ForegroundPid;
                    settled.WorkerCores = game.WorkerCores;
                    settled.PCore = 45;
                    settled.PhiStutter = 0;
                    book.RefreshActivity(settled, settled.ActivityStamp);
                    trial.Tick(settled, book, settled.ActivityStamp, actual, "Synthetic settled game", false, true, false,
                        ThermalStage.Normal, 2, 4, fgBirth, null);
                    for (int i = -2; i < 3; i++)
                    {
                        Assert(!File.Exists(Path.Combine(folder, "stop")) && SceneClassifier.Foreground() == game.ForegroundPid,
                            "Efficiency validation interrupted by foreground change or test timeout");
                        game.ActivityStamp = start + i * 1000;
                        book.RefreshActivity(game, game.ActivityStamp);
                        trial.Tick(game, book, game.ActivityStamp, actual, "Synthetic game", false, true, false,
                            ThermalStage.Normal, 2, 4, fgBirth, null);
                    }
                    Check(trial.Count == 1 && trial.ActiveLeases[0].Pid == one &&
                        trial.ActiveLeases[0].Flags == (JobChange.Priority | JobChange.CpuSets | JobChange.Io) &&
                        JobNative.Inspect(trial.ActiveLeases[0]) == JobResult.Ok && !trial.Governor.Active,
                        "seeded positive evidence permits one verified E-core, priority and low-I/O trial without memory, power or Job changes");
                }
                AcquireTrial(t + 30000);
                if (sets.Length > 1)
                {
                    var live = trial.ActiveLeases[0];
                    Check(JobNative.RetargetCpuSets(live, sets[..^1], trial.Save, out bool changed) == JobResult.Ok &&
                        changed && JobNative.Inspect(live) == JobResult.Ok &&
                        JobNative.RetargetCpuSets(live, sets, trial.Save, out bool returned) == JobResult.Ok &&
                        returned && JobNative.Inspect(live) == JobResult.Ok,
                        "verified CPU-set retarget and retraction respect the write-ahead checkpoint and exact read-back");
                }
                var burst = new FastTelemetryPlane
                {
                    FrameCount = 175, ForegroundFrames = 1, Evidence = FrameEvidence.Valid,
                    DominantSwapChain = 4, P99Ms = 45, PhiStutter = .1f
                };
                burst.Header.ForegroundPid = game.ForegroundPid;
                burst.Header.ForegroundBirth = fgBirth;
                burst.Header.ForegroundEpoch = 2;
                Check(trial.FastRegression(burst, t + 32100) && trial.Count == 0 &&
                    JobNative.Prepare(target, sets, t)?.Flags == JobChange.All,
                    "synthetic slow-frame burst on the next 100 ms tick restores all verified live properties");
                AcquireTrial(t + 66000);
                game.MediaPlayback = true;
                game.ActivityStamp = t + 69000;
                book.RefreshActivity(game, game.ActivityStamp);
                trial.Tick(game, book, game.ActivityStamp, actual, "Synthetic game and newly started playback",
                    false, true, false, ThermalStage.Normal, 2, 4, fgBirth, null);
                Check(trial.Count == 0 && !trial.Governor.Active &&
                    JobNative.Prepare(target, sets, t)?.Flags == JobChange.All && trained.Windows == 80,
                    "new playback during a live E-core trial releases stronger hints without adverse attribution");
                game.MediaPlayback = false;
                AcquireTrial(t + 86000);
                var replay = new List<JobLease>();
                Assert(new LeaseStore(experiment).Load(replay) && replay.Count == 1 && replay[0].Pid == one &&
                    replay[0].Birth == target.Birth && replay[0].Path == target.ImagePath(), "single child recovery identity");
                replay[0].OwnedMask = JobChange.CpuSets;
                replay[0].PendingMask = JobChange.None;
                Check(JobNative.Restore(replay[0]) == JobResult.Ok &&
                    JobNative.RetargetCpuSets(trial.ActiveLeases[0], sets, trial.Save, out bool attempted) == JobResult.Manual &&
                    !attempted, "a manually restored default CPU set cannot be overwritten on the next retarget");
                trial.ResetLearning(t + 88100);
                Check(trial.Count == 0 && trial.Learning.Model.Windows == 0 && JobNative.Prepare(target, sets, t)?.Flags == JobChange.All,
                    "reset during a live trial restores all owned fields and clears learned evidence");
                book.Learning = null;
            }
            Check(new LeaseStore(experiment).Load(entries = new()) && entries.Count == 0 &&
                !File.Exists(Path.Combine(experiment, "governor.wal")),
                "normal rollback journal is clear and no Job assignment was attempted");

            string parallel = Path.Combine(folder, "concurrent-playback");
            Directory.CreateDirectory(parallel);
            using var parallelAudit = new BrainAudit(parallel);
            using var mixed = new HybridJobScheduler(parallel, parallelAudit);
            book.Learning = mixed.Learning;
            // The helper's real PID and birth provide a trustworthy, read-only presenter
            // identity. The replayed media intervals and game metrics are synthetic.
            book.All[self.Id] = self;
            var concurrent = Timing(t);
            concurrent.ForegroundPid = s.ForegroundPid;
            concurrent.WorkerCores = target.Cores;
            concurrent.MediaPlayback = concurrent.SecondaryPresenterVerified = true;
            concurrent.MediaPresenterPid = self.Id;
            concurrent.MediaFps = 30; concurrent.MediaP99 = 36; concurrent.MediaChain = 49;
            concurrent.ProtectedPids = [self.Id];
            var evidence = mixed.Learning.Model;
            var gameFeatures = DecisionContext.From(concurrent, target.Cores);
            for (int i = 0; i < 40; i++)
            {
                evidence.Observe(LearningAction.Observe, gameFeatures, .01, 1);
                evidence.Observe(LearningAction.Yield, gameFeatures, .34, .95);
            }
            evidence.Ensure(target.ImageKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds())!.YieldWins = 5;
            long mixedStart = t + 90000;
            for (int i = -2; i < 3; i++)
            {
                Assert(SceneClassifier.Foreground() == concurrent.ForegroundPid && !File.Exists(Path.Combine(folder, "stop")),
                    "Concurrent playback test interrupted");
                concurrent.ActivityStamp = mixedStart + i * 1000;
                book.RefreshActivity(concurrent, concurrent.ActivityStamp);
                mixed.Tick(concurrent, book, concurrent.ActivityStamp, actual, "Synthetic game and playback",
                    false, true, false, ThermalStage.Normal, 3, 4, book.All[s.ForegroundPid].Birth, null);
            }
            Check(mixed.Count == 1 && mixed.ActiveLeases[0].Pid == one && mixed.ActiveLeases[0].Flags == JobChange.Priority &&
                JobNative.Inspect(mixed.ActiveLeases[0]) == JobResult.Ok,
                "simultaneous playback suppresses E-core promotion on otherwise identical positive game evidence");
            var videoBurst = new FastTelemetryPlane { MediaPresenterPid = self.Id, MediaChain = 49, MediaFps = 29, MediaP99 = 115 };
            Check(mixed.FastRegression(videoBurst, mixedStart + 2100) && mixed.Count == 0 &&
                JobNative.Prepare(target, sets, t)?.Flags == JobChange.All && evidence.Windows == 80 &&
                evidence.Find(target.ImageKey)?.YieldWins == 5 && !mixed.Learning.IsProtected(target.ImageKey),
                "background P99 burst releases the verified worker without reward, escalation or blame");
            book.Learning = null;
        }
        finally { scheduler.Release("Test complete"); }
        return 0;
    }
}
