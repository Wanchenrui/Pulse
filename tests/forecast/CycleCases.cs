namespace Pulse;

// Separate from the default regression set. The same underlying function is
// evaluated at each clock's actual observation times, including jitter.
internal static partial class Program
{
    const int CycleSeed = 731419, ClockSeed = 917539, CycleRepeats = 96;
    const long CycleStart = 500_000;

    static int EvaluateCycles(bool json)
    {
        string[] shapes =
        [
            "after-critical", "expired-critical", "cycle-breakout", "cycle-acceleration",
            "bounded-periodic", "flat-prior-crest", "three-steps", "dominant-middle",
            "single-step", "rapid-growth", "prior-near-miss", "rise-reclaim-rise",
            "narrow-slope", "two-prior-sawteeth", "spaced-burst", "spaced-burst-breakout",
            "sparse-noisy-stop", "quiet-past-fast", "slow-row-restart"
        ];
        string[] modes = ["1Hz", "jitter", "skip", "gap"];
        var families = new List<Report>();
        var clocks = new List<Report>();
        for (int k = 0; k < shapes.Length; k++)
        {
            var group = new Report(shapes[k]);
            families.Add(group);
            for (int c = 0; c < modes.Length; c++)
            {
                var row = new Report(shapes[k], modes[c]);
                clocks.Add(row);
                for (int run = 0; run < CycleRepeats; run++)
                {
                    var samples = CycleTrace(shapes[k], k, run, c);
                    var result = Replay(samples, CycleStart, true);
                    group.Add(result);
                    row.Add(result);
                }
            }
        }
        if (json)
            PrintJson(new { CycleSeed, ClockSeed, CycleRepeats, families, clocks });
        else
        {
            Console.WriteLine("Each pair is 4.2/current. The last column counts same-sample escalations in the current version.");
            Console.WriteLine("family                    runs  >=95   no hit+advice    lead>0s    lead>=5s   reached");
            foreach (var row in families)
            {
                var a = row.Legacy;
                var b = row.Current;
                Console.WriteLine($"{row.Family,-25}{row.Runs,5}{row.Crossings,6}    " +
                    $"{a.UncrossedWithAdvice,4}/{b.UncrossedWithAdvice,-4}    " +
                    $"{a.Early,4}/{b.Early,-4}   {a.Early5,4}/{b.Early5,-4}   {row.ReachedEvents,5}");
            }
        }
        return 0;
    }

    static List<Tick> CycleTrace(string shape, int family, int run, int clock)
    {
        var rng = new Random(CycleSeed + family * 17431 + run * 211);
        var timer = new Random(ClockSeed + run * 991 + clock * 139);
        double Range(double lo, double hi) => lo + rng.NextDouble() * (hi - lo);
        double baseline = Range(84.3, 89.3), previous = Range(95.4, 97.3), growth = Range(.222, .452);
        double delay = shape == "expired-critical" ? Range(86, 117) : Range(24, 38);
        double speed = Range(.69, 1.22);
        double high = Range(93.8, 94.88), amplitude = Range(3.3, 6.35), period = Range(17, 43);
        double floor = high - amplitude, slope = amplitude * 2 / period;
        double shift = Range(.12, .87), noiseScale = Range(.009, .061), magnitude = Range(.325, .81);
        double rapid = Range(.42, 1.25), step = Range(1.25, 3.25);
        double narrow = Range(.065, .115), unit = Range(.36, .48);
        double phase = Range(-Math.PI, Math.PI);

        double PreviousRamp(double t, double top) => t >= -delay ? baseline :
            Math.Max(baseline, top - speed * Math.Max(0, -t - delay - 2));
        double Cycle(double t) => floor + amplitude * (1 - Math.Abs(2 * (t / period - Math.Floor(t / period)) - 1));
        double Pulse(double t) => floor + amplitude * Math.Max(0, 1 - 3.3 * Math.Abs(t) / period);

        // Warm the estimator and episode detector with the earlier crest. Only
        // observations at t >= 0 may count as advance notice for the next rise.
        var samples = new List<Tick>(237);
        for (int i = -148; i <= 88; i++)
        {
            int offset = clock == 0 ? 0 : timer.Next(-185, 186);
            if (clock == 2 && ((i + 400 + run) % 9 == 0 || (i + 400 + run) % 31 is 1 or 2)) continue;
            if (clock == 3 && i is 1 or 2 or 3 or -30 or -31 or -32) continue;
            long elapsed = i * 1000L + offset;
            double t = elapsed / 1000d, burst = t - shift;
            double noise = noiseScale * (.7 * Math.Sin(.61 * t + phase) +
                .5 * Math.Sin(1.92 * t - phase) + .3 * Math.Cos(.247 * t + run));
            double value = shape switch
            {
                "after-critical" or "expired-critical" => t < 0 ? PreviousRamp(t, previous) : baseline + growth * t,
                "cycle-breakout" => t < 0 ? Cycle(t) : floor + t * slope,
                "cycle-acceleration" => t < 0 ? Cycle(t) : floor + t * slope * 2.2,
                "bounded-periodic" => Cycle(t),
                "flat-prior-crest" => t < -delay ? high : baseline + Math.Max(0, t) * growth,
                "three-steps" => 90.75 + (burst >= 16 ? 0 : Math.Clamp(Math.Floor(burst) + 1, 0, 3)) * magnitude,
                "dominant-middle" => 90 + (burst < 0 ? 0 : burst < 1 ? .39 : burst < 2 ? 2.73 : burst < 16 ? 3.73 : 0) * unit,
                "single-step" => 90.5 + (burst is >= 0 and < 16 ? step : 0),
                "rapid-growth" => baseline + Math.Max(0, t) * rapid,
                "prior-near-miss" => t < 0 ? PreviousRamp(t, high) : baseline + growth * t,
                "rise-reclaim-rise" => baseline + Math.Max(0, t) * growth - (t > 8 ? 2.6 : 0),
                "narrow-slope" => 90.9 + Math.Max(0, t) * narrow + .19 * Math.Sin(t * .27),
                "two-prior-sawteeth" => t < -delay ? Cycle(t + delay) : baseline + Math.Max(0, t) * growth,
                "spaced-burst" => Pulse(t < 0 ? t + delay + period * .45 : t - period / 3.3),
                "spaced-burst-breakout" => t < 0 ? Pulse(t + delay + period * .45) : floor + slope * t,
                "sparse-noisy-stop" => t < 0 ? PreviousRamp(t, high) : Math.Min(high, baseline + growth * t),
                "quiet-past-fast" => t < 0 ? PreviousRamp(t, high) : baseline + rapid * t,
                "slow-row-restart" => t < 0 ? PreviousRamp(t, high) : baseline + Math.Max(0, t) * Math.Max(.14, narrow * 1.9),
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            };
            samples.Add(new Tick(CycleStart + elapsed, Math.Clamp(value + noise, 0, 98.8), 44));
        }
        return samples;
    }
}
