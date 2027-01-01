namespace Pulse;

internal readonly record struct Tick(long At, double Used, double Limit);

internal static class Cases
{
    internal const int Repeats = 128, StressRepeats = 96;
    internal static readonly string[] Families =
    [
        "stationary", "one-allocation", "bounded-cycle", "temporary-burst",
        "allocator-noise", "late-release", "noisy-ramp", "chunked-growth",
        "fast-growth", "critical-jump", "pagefile-resize", "border-flutter"
    ];
    internal static readonly string[] Clocks = ["regular", "jitter", "boundary", "skips"];
    internal static readonly string[] Stress =
    [
        "rebound","second-incident","slow-leak","climbing-cycle","near-ceiling-cycle","noisy-plateau",
        "wide-swing","drifting-cycle","growth-after-cleanup","jump-high","growth-stops","slow-stops"
    ];

    static double U(Random random, double low, double high) => low + (high - low) * random.NextDouble();

    static double Triangle(double t, double period)
    {
        double phase = t / period - Math.Floor(t / period);
        return 1 - Math.Abs(2 * phase - 1);
    }

    // One underlying allocation path per seed. Only the clock and dropped
    // observations change between the four copies. No samples are interpolated.
    internal static List<Tick> Primary(int family, int run, int clock, out long begin)
    {
        var result = new List<Tick>(227);
        int seed = family * 4099 + run * 11 + 20261231;
        var rng = new Random(seed);
        var time = new Random(seed + 15613);
        int phase = clock switch { 2 => 0, 0 => 370, _ => time.Next(1000) };
        long basis = 5_000_000 + phase;
        int start = rng.Next(42, 71);
        double h = U(rng, 82, 90), near = U(rng, 88, 92);
        double step = U(rng, 1.2, Math.Max(1.2, 94.5 - h));
        double amplitude = U(rng, .008, .11), period = U(rng, 20, 64);
        int length = rng.Next(70, 136), fastLength = rng.Next(9, 26);
        double width = U(rng, 4, 14);
        int chunks = rng.Next(8, 15);
        var moments = new int[chunks];
        for (int j = 0; j < chunks; j++)
            moments[j] = (int)Math.Round((j + U(rng, .3, .95)) * length / chunks);
        double noise = 0;
        // The initial time is jittered by at most 95 ms. A 250 ms margin
        // includes the first growth sample without admitting its predecessor.
        begin = basis + 1000L * start - 250;
        for (int i = 0; i <= 226; i++)
        {
            double t = i - start;
            double limit = family == 10 && t >= 0 ? 54 : 44;
            noise = .66 * noise + U(rng, -amplitude, amplitude);
            double disturbance = noise + .035 * Math.Sin(2 * Math.PI * (t + run) / 23);
            double fraction = Math.Clamp(t / length, 0, 1);
            double value = family switch
            {
                0 => near + disturbance,
                1 => h + (t >= 0 ? step : 0) + disturbance * .35,
                2 => near - 2.4 + 4.4 * Triangle(t, period) + disturbance * .5,
                3 => h + (94 - h) * Math.Exp(-Math.Pow((t - 30) / width, 2)) + disturbance,
                4 => near - .75 + disturbance * 3 + U(rng, -.09, .09),
                5 => h + (93.5 - h) * fraction * (t > length + 8 ? .05 : 1) + disturbance,
                6 => h + (97 - h) * fraction + disturbance + .32 * Math.Sin(t * .23),
                7 => h + (97 - h) * moments.Count(x => x <= t) / moments.Length + disturbance,
                8 => h + (97 - h) * Math.Clamp(t / fastLength, 0, 1) + disturbance + .22 * Math.Sin(.83 * t),
                9 => (t >= 0 ? 96.5 : near) + disturbance,
                10 => (near + .045 * Math.Clamp(t + 35, 0, 80)) * 44 / limit + disturbance,
                11 => t < 0 ? 93.2 + disturbance : 94.97 + .23 * Math.Sin(2 * Math.PI * t / 7.5) + disturbance * .55,
                _ => throw new ArgumentOutOfRangeException(nameof(family))
            };
            int skew = clock switch
            {
                0 => 0,
                1 => time.Next(-75, 76),
                2 => time.Next(-12, 13),
                _ => time.Next(-95, 96)
            };
            if (clock == 3 && (i % 11 == 5 || i % 59 is 15 or 16)) continue;
            result.Add(new Tick(basis + 1000 * i + skew, Math.Clamp(value, 0, 99.9), limit));
        }
        return result;
    }

    // Additional shapes challenge the recent-peak filter. Prior samples
    // warm the estimator, but only the designated later interval is scored.
    internal static List<Tick> Secondary(int family, int run, out long begin)
    {
        var result = new List<Tick>(301);
        var rng = new Random(20270103 + family * 7019 + run * 577);
        var time = new Random(30000 + run);
        int start = rng.Next(66, 84);
        double plateau = U(rng, 93.4, 94.9), lower = U(rng, 78, 90), span = rng.Next(10, 27);
        double smoothed = 0, leak = U(rng, .009, .035);
        double phase = U(rng, 0, 70), period = U(rng, 15, 58);
        double noise = U(rng, .012, .093);
        int offset = time.Next(0, 1000);
        begin = 5_000_000 + offset + start * 1000 - 150;
        for (int i = 0; i <= 300; i++)
        {
            double t = i - start;
            long at = 5_000_000 + offset + i * 1000 + time.Next(-130, 131);
            if (run % 4 == 3 && i % 17 == 4) continue;
            smoothed = .6 * smoothed + U(rng, -noise, noise);
            double growth = Math.Clamp(t / span, 0, 1);
            double cycle = Triangle(phase + t, period);
            double value = family switch
            {
                0 => t < -16 ? plateau : lower + (96.3 - lower) * growth,
                1 => t < -32 ? 96.2 : lower + (96.3 - lower) * growth,
                2 => 92 + leak * Math.Max(0, t) + .18 * Math.Sin(.2 * t),
                3 => 86 + 3.3 * cycle + .063 * Math.Max(0, t),
                4 => 90 + 4.55 * cycle,
                5 => 94.2 + 3.1 * smoothed,
                6 => lower + (94.0 - lower) * Triangle(phase + t, period + 45),
                7 => 91 + 1.55 * Math.Sin(2 * Math.PI * (t + phase) / period) + .30 * Math.Sin(t * .2),
                8 => 88 + Math.Clamp(t / 73, 0, 1) * 7.6 - 1.4 * (t > 25 && t < 48 ? 1 : 0),
                9 => 88 + U(rng, -.09, .09) + (t > 0 ? 6.4 : .3) + .18 * Math.Sin(t / 3),
                10 => 88 + 6.4 * Math.Min(1, Math.Max(0, t / 25)),
                11 => lower + (94.8 - lower) * Math.Clamp(t / 100, 0, 1),
                _ => throw new ArgumentOutOfRangeException(nameof(family))
            };
            value = Math.Clamp(value + smoothed, 0, 99.9);
            // The bounded controls intentionally stop just below the target.
            if (family is 4 or 5 or 6 or 7 or 9 or 10 or 11) value = Math.Min(94.98, value);
            result.Add(new Tick(at, value, 44));
        }
        return result;
    }
}
