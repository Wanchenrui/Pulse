#nullable enable
namespace Pulse;

// Reuse the complete rolling capture in tests/frame-replay. This compares
// guards with a fixed action time. It never schedules or opens a process.
internal static class Cadence
{
    private static readonly ContextIdentity Context = new(157, 100000, 10, 150, ThermalStage.Normal, true, false, 201, 100100);
    private static readonly CandidateLoad Load = new(new Guid("00000000-0000-0000-0000-000000000001"), 4, 2, 123456);
    private static readonly string[] Delays = ["main", "50to100", "150", "500", "0to600", "10or510"];

    // A true cap change can also look like an improvement. Make the final
    // pre-action FPS estimate slightly low with one 18–31 ms interruption.
    internal static int Capped(double[] times, int trial, int fps)
    {
        var random = new Random(13547 + 99991 * trial);
        times[0] = -4000;
        int i = 0;
        while (times[i] < 15000)
        {
            double start = times[i], dt = 10 + (2 * random.NextDouble() - 1) * .42;
            random.NextDouble(); // Match the second draw in FrameReplay.Generate.
            if (start < 4500 && start + dt >= 4500) dt += 18 + trial % 14;
            if (start >= 5000) dt = 1000d / fps;
            times[++i] = start + dt;
        }
        return i + 1;
    }

    private static void Check(string scenario, int phase)
    {
        int trials = phase == 0 ? 1200 : 256;
        int started = 0, severe = 0, withdrawn = 0, plus = 0, minus = 0, other = 0;
        int first = int.MaxValue, last = 0;
        double[] history = new double[4096], scratch = new double[1024];
        for (int k = 0; k < trials; k++)
        {
            int seed = k + (phase == 0 ? 0 : 2048);
            int frames = scenario switch
            {
                "cap109" => Capped(history, seed, 109),
                "cap116" => Capped(history, seed, 116),
                _ => FrameReplay.Generate(history, scenario, seed)
            };
            var s = new Sample
            {
                ForegroundPid = Context.Pid, ForegroundFrames = true, GameForeground = true,
                FrameEpoch = Context.Epoch, FrameChain = Context.Chain, PresentPid = Context.Presenter,
                Evidence = FrameEvidence.Valid, PCore = 76, ECore = 49, Cpu = 57, Gpu = 48, Commit = 59,
                WorkerCores = Load.Cores, Down = 700
            };
            var guard = new ComparisonGuard();
            var window = new LearningWindow();
            double initial = double.NaN;
            bool lost = false;
            for (int t = 1; t <= 15; t++)
            {
                int? age = phase switch
                {
                    2 => 150, 3 => 500, 4 => (k * 1987 + t * 101) % 601,
                    5 => t % 2 == 0 ? 10 : 510, _ => null
                };
                FrameReplay.Capture(s, history, frames, scratch, k, t, age);
                long now = s.ActivityStamp;
                if (t > 5 && LearningWindow.Severe(initial, s)) { severe++; break; }
                bool evaluating = window.Evaluating;
                bool scored = window.Tick(s, Context, t > 5 ? Load : default, now, true, out var result);
                if (t == 5)
                {
                    if (!window.Begin(LearningAction.Yield, s, Context, Load, now)) break;
                    guard.Arm(s, now);
                    initial = LearningWindow.Tail(s);
                    started++;
                }
                if (t <= 5) continue;
                lost |= evaluating && !scored && !window.Evaluating;
                if (guard.StopReason(s, now, true, lost).Length != 0)
                {
                    if (scored) throw new InvalidOperationException("Guard and score collided");
                    withdrawn++;
                    first = Math.Min(first, t - 5);
                    last = Math.Max(last, t - 5);
                    break;
                }
                if (!scored) continue;
                if (result.Reward <= -.08) minus++;
                else if (result.Weight >= .50 && result.Reward > .04) plus++;
                else other++;
                break;
            }
        }
        if (severe + withdrawn + plus + minus + other != started ||
            scenario is "worse" or "cap116" && (withdrawn != trials || last > 10))
            throw new InvalidOperationException($"Inconsistent guard outcome for {scenario}, phase {phase}");
        Console.WriteLine($"{Delays[phase]},{scenario},{trials},{started},{severe},{withdrawn},{plus + minus + other},{plus},{minus},{other},{(last == 0 ? 0 : first)},{last}");
    }

    private static void Main()
    {
        Console.WriteLine("delayMs,scenario,trials,started,severe,guard,scored,positive,negative,other,firstGuardSec,lastGuardSec");
        foreach (var scenario in new[] { "improve", "worse", "sparse", "sparseGain", "packets", "packetsGain", "cap109", "cap116" })
            for (int phase = 0; phase < Delays.Length; phase++) Check(scenario, phase);
    }
}
