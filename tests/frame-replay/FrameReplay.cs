#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Pulse;

// The production frame statistics and learning window need only this host shape.
// No ETW listener, process book, learner, governor or scheduler is constructed.
internal static class App
{
    internal static bool OwnSession => false;
    internal static string Channel => ".FrameReplay";
}

partial class Sample
{
    public long Time;
    public double Fps, Low, P50, P95, P99, PhiStutter;
    public int ForegroundPid, FrameCount, PresentPid, Spikes;
    public int[] Bins = new int[7];
    internal ulong FrameEpoch, FrameChain;
    public int MediaPresenterPid;
    internal ulong MediaChain;
    public double MediaFps = double.NaN, MediaP99 = double.NaN;
    public bool ForegroundFrames, Fullscreen, Locked, IsLoadingScreen;
    public double Commit = double.NaN, Pool = double.NaN, Forecast = double.NaN, Memory = double.NaN;
    public double Available = double.NaN, Limit = double.NaN, Total = double.NaN;
}

[JsonSourceGenerationOptions(IncludeFields = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DecisionTrace))]
[JsonSerializable(typeof(BrainConfig))]
internal partial class Json : JsonSerializerContext { }

internal static partial class FrameReplay
{
    private const int ChangeMs = 5000;
    private static readonly ContextIdentity Context = new(157, 100000, 10, 150, ThermalStage.Normal, true, false, 201, 100100);
    private static readonly CandidateLoad Load = new(new Guid("00000000-0000-0000-0000-000000000001"), 4, 2, 123456);
    internal static readonly string[] Cases =
    [
        "even", "improve", "worse", "oneStall", "sparse", "sparseGain", "packets", "packetsGain",
        "highJitter", "tail4", "trialMove", "ramp", "predictable", "afterOne"
    ];

    // Generate every frame before scoring. Decisions to reject a comparison can never
    // change the next trial's inputs. Time zero is an arbitrary point in an active stream.
    internal static int Generate(double[] history, string scenario, int trial,
        int changeMs = ChangeMs, int throughMs = 15000)
    {
        var random = new Random(13547 + 99991 * trial);
        history[0] = -4000;
        int frame = 0;
        while (history[frame] < throughMs)
        {
            double start = history[frame], u = random.NextDouble() * 2 - 1, v = random.NextDouble();
            double dt = 10 + u * (scenario == "highJitter" ? 2.75 : .42);
            if (scenario == "oneStall" && start < 0 && start + dt >= 0 ||
                scenario == "afterOne" && start < 9000 && start + dt >= 9000) dt += 60;
            if (scenario is "sparse" or "sparseGain" && v < .003) dt += 24 + Math.Abs(u) * 16;
            if (scenario is "packets" or "packetsGain" && Math.Floor(start / 1000) % 3 == 0 && v < .03) dt += 26;
            if (scenario == "tail4" && v < .013) dt += 6;
            if (scenario == "trialMove" && Math.Abs(start - 4800) <= 95) dt += 8;
            if (scenario == "predictable" && frame % 180 == 85) dt += 18;
            if (scenario == "ramp") dt *= 1.1 - .2 * Math.Clamp((start - 3000) / 7000, 0, 1);
            if (start >= changeMs)
            {
                if (scenario is "improve" or "sparseGain" or "packetsGain") dt *= .91;
                if (scenario == "worse") dt *= 1.16;
            }
            history[++frame] = start + dt;
        }
        return frame + 1;
    }

    private static int First(double[] times, int count, double at)
    {
        int i = Array.BinarySearch(times, 0, count, at);
        return i < 0 ? ~i : i;
    }

    // Frames.SampleFast keeps both ends of an interval inside the last 3 seconds.
    // FPS uses the shorter horizon relative to the latest frame, like CopyDominant.
    internal static void Capture(Sample s, double[] times, int count, double[] scratch, int trial, int tick,
        int? ageMs = null)
    {
        long now = tick * 1000L;
        long snap = now - (ageMs ?? (50 + (trial + tick * 11) % 51));
        int start = First(times, count, snap - 3000);
        int end = First(times, count, snap);
        if (times[end] > snap) end--;
        int head = First(times, count, times[end] - 1150);
        s.Fps = (end - head) * 1000d / (times[end] - times[head]);
        s.FrameCount = end - start;
        for (int k = 0; k < s.FrameCount; k++) scratch[k] = times[start + k + 1] - times[start + k];
        PresentListener.PacingFromIntervals(scratch, s.FrameCount, out s.Spikes, out s.P50, out s.P95,
            out s.P99, out s.Low, out s.PhiStutter, s.Bins);
        s.ActivityStamp = now;
        s.FrameSampleQpc = snap * Stopwatch.Frequency / 1000;
        s.FramePublishQpc = s.FrameSampleQpc + Stopwatch.Frequency / 10000;
#if !REFERENCE420
        s.ProcessScanStamp = now;
#endif
    }

    private static void Run(string scenario, int trials)
    {
        int started = 0, positive = 0, negative = 0, scored = 0, severe = 0;
        var history = new double[4096];
        var scratch = new double[1024];
        for (int trial = 0; trial < trials; trial++)
        {
            int count = Generate(history, scenario, trial);
            var window = new LearningWindow();
            var s = new Sample
            {
                ForegroundPid = Context.Pid, ForegroundFrames = true, GameForeground = true,
                FrameEpoch = Context.Epoch, FrameChain = Context.Chain, PresentPid = Context.Presenter,
                Evidence = FrameEvidence.Valid, PCore = 76, ECore = 49, Cpu = 57, Gpu = 48, Commit = 59,
                WorkerCores = Load.Cores, Down = 700
            };
            bool alarm = false;
            double initial = double.NaN;
            for (int t = 1; t <= 15; t++)
            {
                Capture(s, history, count, scratch, trial, t);
                long now = s.ActivityStamp;
                if (now > ChangeMs && LearningWindow.Severe(initial, s)) alarm = true;
                bool complete = window.Tick(s, Context, now <= ChangeMs ? default : Load, now, true, out var result);
                if (now == ChangeMs)
                {
                    initial = LearningWindow.Tail(s);
                    if (!window.Begin(LearningAction.Yield, s, Context, Load, now)) break;
                    started++;
                }
                if (!complete || result.Action != LearningAction.Yield) continue;
                scored++;
                if (result.Weight >= .50 && result.Reward > .04) positive++;
                if (result.Reward <= -.08) negative++;
            }
            if (alarm) severe++;
        }
        if (scored > started || positive + negative > scored || severe > started ||
            scenario == "even" && (scored != trials || positive + negative + severe != 0) ||
            scenario == "afterOne" && (severe != trials || positive != 0))
            throw new InvalidOperationException("Inconsistent comparison: " + scenario);
        Console.WriteLine($"{scenario},{trials},{started},{trials - started},{scored},{positive},{negative},{severe}");
    }

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
#if !REFERENCE420
        PresentListener.CheckBatches();
#endif
        int trials = args.Length == 0 ? 1200 : int.Parse(args.Single(), CultureInfo.InvariantCulture);
        if (trials is < 1 or > 12000) throw new ArgumentOutOfRangeException(nameof(trials));
        Console.WriteLine("scenario,trials,baselineAccepted,baselineRejected,scored,positive,negative,severe");
        foreach (var scenario in Cases) Run(scenario, trials);
        return 0;
    }
}
