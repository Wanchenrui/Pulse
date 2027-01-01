namespace Pulse;

// Until the last few seconds the two futures have identical measurements,
// including their clocks, small disturbances and any previous crest. This
// makes the cost of an early projection explicit without counting a silent
// estimator as having diagnosed the release.
internal static partial class Program
{
    const int PairsPerShape = 256, PairSeed = 26301013;
    static int EvaluatePairs()
    {
        string[] shape = ["ramp", "prior-return", "fast-ramp", "repeated"];
        List<object> counts = new();
        for (int k = 0; k < shape.Length; k++)
        {
            var old = new Counterfactual();
            var next = new Counterfactual();
            for (int j = 0; j < PairsPerShape; j++)
            {
                var random = new Random(PairSeed + k * 3079 + j * 197);
                double U(double a, double b) => a + (b - a) * random.NextDouble();
                double floor = U(83.8, 89.4);
                double width = k == 2 ? U(8.5, 14.5) : U(21, 53);
                double rate = (95.25 - floor) / width;
                double prior = U(92.3, 94.8), noise = U(.01, .15);
                long at = 450_000;
                var common = new List<Tick>();
                // Use the completed path only in the generator. The two
                // estimators are fresh and see their own ticks in order.
                int untilHit = random.Next(1, 5);
                int skipped = random.Next(3, 6);
                for (int i = -93; i <= Math.Ceiling(width + 28); i++)
                {
                    if (i < -10 && j % 4 == 2 && i % skipped == 0) continue;
                    long t = i * 1000L + (j % 4 == 0 ? 0 : random.Next(-137, 138));
                    double sec = t / 1000d, v;
                    if (sec < 0)
                    {
                        double tri = 1 - Math.Abs(2 * (sec / 27 - Math.Floor(sec / 27)) - 1);
                        v = k switch
                        {
                            1 => Math.Max(floor, prior - Math.Abs(sec + 29) * .64),
                            3 => floor + (prior - floor) * tri,
                            _ => floor
                        };
                    }
                    else v = Math.Min(97, floor + rate * sec);
                    v += U(-noise, noise);
                    common.Add(new Tick(at + t, v, 44));
                }
                int hit = common.FindIndex(t => t.At >= at && t.Used >= 95);
                int fork = hit - untilHit;
                if (fork <= 0 || hit < fork || common[hit].At - common[fork].At >= 5000)
                    throw new InvalidOperationException("Invalid common prefix or fork.");
                var released = new List<Tick>(common);
                for (int i = fork; i < common.Count; i++)
                    released[i] = common[i] with { Used = floor + U(-noise, noise) };
                var up = Replay(common, at, true);
                var down = Replay(released, at, true);
                if (down.FirstCrossing != null || up.FirstCrossing == null)
                    throw new InvalidOperationException("Both paths must branch before 95%.");
                long boundary = common[fork].At;
                old.Add(up.Legacy, down.Legacy, up.FirstCrossing.Value, boundary);
                next.Add(up.Current, down.Current, up.FirstCrossing.Value, boundary);
            }
            counts.Add(new { family = shape[k], pairs = PairsPerShape, legacy = old, current = next });
        }
        PrintJson(new { PairSeed, counts });
        return 0;
    }

    sealed class Counterfactual
    {
        public int Advance5 { get; private set; }
        public int AdvisedBeforeFork { get; private set; }
        public int AdviceOnReleased { get; private set; }
        public int NoEarlyAdviceOnEither { get; private set; }
        public void Add(List<Estimate> rising, List<Estimate> released, long hit, long fork)
        {
            var a = rising.TakeWhile(e => e.At < fork);
            var b = released.TakeWhile(e => e.At < fork);
            if (!a.SequenceEqual(b)) throw new InvalidOperationException("Later data affected a past prediction.");
            bool ahead = rising.Any(e => e.At <= hit - 5000);
            if (ahead && !b.Any()) throw new InvalidOperationException("Unmatched early warning.");
            if (ahead) Advance5++;
            if (a.Any()) AdvisedBeforeFork++; else NoEarlyAdviceOnEither++;
            if (released.Count != 0) AdviceOnReleased++;
        }
    }
}
