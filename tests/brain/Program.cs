#nullable enable
using System.Text;
using System.Text.Json.Serialization;

namespace Pulse;

// Only the pure frame statistics routine is called. No ETW listener is instantiated.
internal static class App
{
    internal static bool OwnSession => false;
    internal static string Channel => ".BrainTests";
}

// Neutral replicas of the host's data shape for the standalone AOT tests.
partial class Sample
{
    public long Time;
    public double Fps = double.NaN, Low = double.NaN, P50 = double.NaN, P95 = double.NaN, P99 = double.NaN, PhiStutter = 0;
    public int ForegroundPid, FrameCount, PresentPid;
    public int Spikes;
    public int[] Bins = new int[7];
    internal ulong FrameEpoch, FrameChain;
    public int MediaPresenterPid;
    internal ulong MediaChain;
    public double MediaFps = double.NaN, MediaP99 = double.NaN;
    public bool ForegroundFrames, Fullscreen, Locked, IsLoadingScreen;
    public double Commit = double.NaN, Pool = double.NaN, Forecast = double.NaN, Memory = double.NaN;
    public double Available = double.NaN, Limit = double.NaN, Total = double.NaN;
}

[JsonSourceGenerationOptions(IncludeFields = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DecisionTrace))]
[JsonSerializable(typeof(BrainConfig))]
internal partial class Json : JsonSerializerContext { }

internal static partial class Test
{
    private static int checks;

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

    private static void Assert(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    private static void Check(bool ok, string name)
    {
        Assert(ok, name);
        Console.WriteLine($"[{++checks:00}] PASS {name}");
    }

    private static string Session(string id)
    {
        Assert(Guid.TryParseExact(id, "N", out _), "invalid test run identifier");
        return Path.Combine(AppContext.BaseDirectory, "runs", id);
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
#if PULSE_REPLAY
            return Comparison(args);
#else
            if (args.Length > 0 && args[0] == "--job-keeper") return BrainEngine.RunJobKeeper(args);
            return args switch
            {
                [] => CheckAll(),
                ["--idle-restore"] => IdleRestore(),
                ["--memory-priority", ..] => MemoryPriorityProbe(args),
                ["--dispatch"] => DispatchProbe(),
                ["--batch"] => RunBatch(),
                ["--helper", var id, "crash" or "recover" or "manual" or "feedback"] => TestBatch(id, args[2]),
                _ => throw new ArgumentException("Use run.ps1, optionally with -IdleRestore, -Dispatch, or -Batch")
            };
#endif
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL " + ex);
            return 1;
        }
    }
}
