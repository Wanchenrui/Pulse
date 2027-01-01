#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Pulse;

internal static partial class ControllerReplay
{
    internal static long Clock;
    private static readonly double[] Frames = new double[16384], Scratch = new double[1024];
    private static Trial? running;

    // Diagnostic taps in the isolated source copy. Neither takes part in a decision.
    internal static void ResetAt(string reason)
    {
        if (running is not { Start: > 0, Stop: 0, ResetTime: 0 } trial) return;
        trial.ResetTime = Clock;
        trial.ResetReason = reason;
    }

    internal static void Released(string reason)
    {
        if (running is not { Start: > 0, Stop: 0, ExitTime: 0 } trial) return;
        trial.ExitTime = Clock;
        trial.ExitReason = reason;
    }

    internal static void Assessed(WindowResult result, bool improved, bool bad)
    {
        if (result.Action != LearningAction.Yield || running is not { Start: > 0, Stop: 0 } trial) return;
        trial.Outcome = improved ? "positive" : bad ? "negative" : "neutral";
        trial.Reward = result.Reward;
        trial.Weight = result.Weight;
    }

    private sealed class Trial(string name, int seed)
    {
        internal int Start, Stop, Again, FirstPid, Workers, Scored, Blocks;
        internal bool Evaluating, Lost;
        internal string Initial = "", ResetReason = "", ExitReason = "";
        internal long ResetTime, ExitTime;
        internal double StartFps, StartP50;
        internal string Outcome = "unscored";
        internal double? Reward, Weight;
        private double previousFps, previousP50, referenceFps, referenceP50;
        private double fromFps, fromP50, toFps, toP50;
        private int referenceCap, previousCap;

        // These are raw cadence candidates. The policy can wait for confirmation.
        internal void Observe(Sample s, int now)
        {
            if (Start > 0 && Stop == 0 && ExitTime == 0)
            {
                if (referenceCap == 0 && HybridJobScheduler.PossibleCap(StartFps, s.Fps, s.P50, s.P95))
                {
                    referenceCap = now;
                    referenceFps = s.Fps;
                    referenceP50 = s.P50;
                }
                if (previousCap == 0 && HybridJobScheduler.PossibleCap(previousFps, s.Fps, s.P50, s.P95))
                {
                    previousCap = now;
                    fromFps = previousFps;
                    fromP50 = previousP50;
                    toFps = s.Fps;
                    toP50 = s.P50;
                }
            }
            previousFps = s.Fps;
            previousP50 = s.P50;
        }

        private static string Text(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        internal void Write(int active)
        {
            Console.WriteLine($"{(seed < 0 ? "guard" : "frames")},{name},{seed},{Start},{Stop},{Again},{Workers},{FirstPid}," +
                $"{Evaluating},{Lost},{Scored},{JobNative.Prepared},{JobNative.Applied},{JobNative.Restored},{active},{Blocks}," +
                $"{Text(Initial)},{Text(ResetReason)},{ResetTime},{Text(ExitReason)},{ExitTime},{referenceCap},{previousCap}," +
                $"{StartFps:F4},{StartP50:F4},{referenceFps:F4},{referenceP50:F4},{fromFps:F4},{fromP50:F4},{toFps:F4},{toP50:F4}," +
                $"{Outcome},{Reward:F6},{Weight:F6}");
        }
    }

    // Scripted cases describe an explicit block for each synthetic policy tick.
    // Raw frame cases instead run the full non-overlapping FeedBlocks path.
    private static void ScriptedBlock(Sample s, ContextIdentity id, SeqLockBus bus, HybridJobScheduler scheduler,
        int tick, int now)
    {
        if (scheduler.Live.Packing == 0) return;
        var block = new FrameBlock
        {
            BlockId = tick, StartQpc = (now - 1000L) * Stopwatch.Frequency / 1000, EndQpc = now * Stopwatch.Frequency / 1000,
            ForegroundEpoch = id.Epoch, LeaseEpoch = scheduler.LeaseEpoch, SwapChain = id.Chain,
            Birth = id.Birth, Pid = id.Pid, FrameCount = (int)s.Fps, Slowest1PctMeanMs = 1000d / s.Low,
            PhiBlock = s.PhiStutter, Evidence = s.FrameTimingExpired ? FrameEvidence.Insufficient : FrameEvidence.Valid
        };
        bus.PublishFrameBlock(block);
        scheduler.DrainSprtBlocks(id.Stage);
    }

    private static Trial Run(string name, int seed = -1)
    {
        bool raw = seed >= 0, anti = name.StartsWith("anti", StringComparison.Ordinal);
        bool custom = name is "custom" or "customDrop" or "hot";
        var id = name == "hot" ? Game with { Stage = ThermalStage.Mild } : Game;
        int count = anti || custom ? 1 : name switch { "over64" => 65, "at64" => 64, _ => 4 };
        int period = name switch { "slowPoll" => 1300, "fastPoll" => 920, _ => 1000 };
        int lastScan = 0, ticks = raw ? 72 : anti ? 108 : 81;
        var trial = running = new Trial(name, seed);
        JobNative.Clear();
        OfflineFiles.Writes.Clear();
        Clock = 0;
        using var book = new ProcessBook();
        using var audit = new BrainAudit(OfflineFiles.Root);
        using var scheduler = new HybridJobScheduler(OfflineFiles.Root, audit);
        var window = (LearningWindow)Window.GetValue(scheduler.Learning)!;
        var bus = new SeqLockBus();
        using var wake = bus.BrainWake;
        scheduler.AttachBus(bus);
        book.Learning = scheduler.Learning;
        book.Bus = bus;
        SeedBook(book, id, count, name);
        var config = new BrainConfig
        {
            DryRun = false, QosHealer = false, AntiHijack = anti, MemoryShield = false,
            Spillover = false, JobGovernor = false, Learning = name != "learningOff"
        };
        if (!config.Learning) scheduler.Learning.Enabled = false;
        var exempt = new HashSet<(int, long)>();
        var source = raw ? PresentListener.SyntheticSource() : null;
        int length = raw ? FrameReplay.Generate(Frames, name, seed, int.MaxValue, 75000) : 0;
        try
        {
            for (int tick = 1; tick <= ticks; tick++)
            {
                int now = period * tick;
                if (name.StartsWith("noScan", StringComparison.Ordinal) && trial.Start > 0 && now == trial.Start + 1000)
                    now -= 230;
                if (name == "backward" && tick >= 9) now -= 3500;
                if (name == "antiGap" && tick >= 2) now += 29000;
                if (name == "antiFocus" && tick == 31) id = id with { Epoch = id.Epoch + 1 };
                if (name == "antiNewChain" && tick == 31) id = id with { Chain = id.Chain + 1 };
                config.DryRun = name == "antiSimulation" && tick is >= 2 and <= 30;
                int dt = trial.Start > 0 ? now - trial.Start : 0;
                var s = Reading(now, id);
                if (raw) FrameReplay.Capture(s, Frames, length, Scratch, seed, tick);
                else Script(name, tick, dt, s, book, config, ref id, exempt);
                Load(name, dt, s, book, count, anti, custom);
                bool scan = lastScan == 0 || now - lastScan >= 850 || now < lastScan;
                if (scan) lastScan = now;
                s.ProcessScanStamp = lastScan;
                book.RefreshActivity(s, now);
                Clock = now;
                while (bus.CurrentForegroundEpoch < id.Epoch) bus.NextForegroundEpoch();
                if (source != null) source.FeedSynthetic(Frames, length, s.FrameSampleQpc, id, scheduler, bus);
                else if (dt > 0) ScriptedBlock(s, id, bus, scheduler, tick, now);
                trial.Observe(s, now);
                scheduler.Tick(s, book, now, config, "game", config.DryRun, scan, s.Paused,
                    id.Stage, id.Epoch, id.Chain, id.Birth, exempt, custom && name != "hot", id.Presenter);
                int active = scheduler.Live.Active;
                if (trial.Start == 0 && active > 0)
                {
                    trial.Start = now;
                    trial.Workers = active;
                    trial.FirstPid = scheduler.ActiveLeases[0].Pid;
                    trial.Evaluating = window.Evaluating;
                    trial.Lost = scheduler.Learning.ComparisonLost;
                    trial.Initial = window.Rejection;
                    trial.StartFps = s.Fps;
                    trial.StartP50 = s.P50;
                    // The first successfully applied hint sets the change point.
                    // The identical seed regenerates an unchanged pre-action prefix.
                    if (raw) length = FrameReplay.Generate(Frames, name, seed, now, 75000);
                }
                if (trial.Stop == 0) trial.Scored = scheduler.Learning.Model.Samples(LearningAction.Yield);
                if (trial.Start > 0 && active == 0 && trial.Stop == 0) trial.Stop = now;
                if (trial.Stop > 0 && active > 0 && trial.Again == 0)
                {
                    trial.Again = now;
                    if (raw) break;
                }
            }
            trial.Blocks = source?.SyntheticBlocks ?? 0;
            trial.Write(scheduler.Live.Active);
            return trial;
        }
        finally
        {
            running = null;
            source?.CloseSyntheticSource();
        }
    }

    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private static int Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        string? attemptedLibrary = null;
        NativeLibrary.SetDllImportResolver(typeof(ControllerReplay).Assembly, (library, _, _) =>
        {
            attemptedLibrary = library;
            throw new InvalidOperationException("Native access during offline test: " + library);
        });
        MemoryTests();
        Console.WriteLine("suite,scenario,seed,on,off,again,workers,firstPid,eval,baselineLost,score,prepared,applied,restored," +
            "activeAtEnd,blocks,initialReason,reset,resetAt,actualExit,exitAt,refCap,priorCap,firstFps,firstP50,refNowFps," +
            "refNowP50,priorFps,priorP50,priorNowFps,priorNowP50,outcome,reward,weight");
        var cases = new HashSet<string>();
        foreach (var (start, stop, names) in Guards)
        foreach (string name in names.Split(' '))
        {
            Require(cases.Add(name), "Duplicate " + name);
            var trial = Run(name);
            Require(trial.Start == start && trial.Stop == stop, $"{name}: observed {trial.Start}/{trial.Stop} ms");
            if (stop == 5770 || name is "lastAudio" or "lastWhite" or "lastManual" or "lastPID" or "lastPause")
                Require(trial.Scored == 0, "Protected trial was scored: " + name);
            if (name == "over64") Require(trial.FirstPid == 900120 && trial.Workers == 1, "Oversized group displaced another group");
            if (name == "at64") Require(trial.Workers == 64, "Boundary group was not admitted");
            if (name == "failed") Require(JobNative.Applied > 0 && JobNative.Applied == JobNative.Restored, "Partial apply leaked");
        }
        int sequences = 0;
        foreach (string name in FrameReplay.Cases)
        {
            int runs = name switch { "sparseGain" or "packetsGain" => 120, "worse" or "sparse" or "packets" => 60, _ => 12 };
            for (int i = 0; i < runs; i++)
            {
                var trial = Run(name, i);
                Require(trial.Start > 0 && trial.Stop > trial.Start && trial.Blocks > 0 && trial.ExitTime > 0, $"{name}/{i}: incomplete");
                Require((trial.Outcome == "unscored") == (trial.Scored == 0), $"{name}/{i}: score mismatch");
                int hold = trial.Stop - trial.Start;
                if (name == "worse") Require(hold is 5000 or 6000 && trial.Scored == 0 && trial.Again - trial.Stop >= 30000,
                    $"Slowdown {i}: hold {hold} ms, score {trial.Scored}");
                if (name == "even") Require(hold == 10000 && trial.Scored == 1, "Unchanged run");
                if (name == "improve") Require(hold == 60000 && trial.Outcome == "positive", "Stable improvement");
                sequences++;
            }
        }
        Require(cases.Count == 81 && sequences == 528, "Missing trial");
        Require(attemptedLibrary == null, "Unexpected native lookup: " + attemptedLibrary);
        Require(!Directory.Exists(OfflineFiles.Root), "Unexpected state directory");
        return 0;
    }
}
