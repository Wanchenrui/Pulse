namespace Pulse;

internal static partial class Program
{
    // Each pair shares initial allocations and noise. Only the later
    // trend differs. The second set uses fresh seeds after model choice.
    static int CheckAllocations()
    {
        PrintJson(new { families=Allocations(0), holdout=Allocations(83_531) });
        return 0;
    }

    static Report[] Allocations(int offset)
    {
        var reports = new Report[]
        {
            new("two-steps-flat"), new("two-steps-drift"),
            new("two-steps-noisy-flat"), new("two-steps-noisy-drift"),
            new("two-steps-release"), new("two-steps-staircase")
        };
        for (int run = 0; run < 512; run++)
        {
            var parameters = new Random(701777 + run * 769 + offset);
            var clock = new Random(22001 + run * 53 + offset);
            double draw(double a,double b) => a + (b-a)*parameters.NextDouble();
            int begin = parameters.Next(62,88);
            int spacing = parameters.Next(3,15);
            double first = draw(.08,.55), second = first * draw(.68,1.45);
            double ceiling = draw(92.6,94.60), rate = draw(.012,.048);
            double before = ceiling - first - second;
            double ripple = 0;
            int duration = parameters.Next(8,30);
            int stepSpan = parameters.Next(4,12);
            var sets = reports.Select(_=>new List<Tick>(400)).ToArray();
            for (int i = 0; i < 400; i++)
            {
                long at = 1_000_000 + i * 1000L + clock.Next(-99,100);
                ripple = .62 * ripple + draw(-1,1);
                int since = i - begin;
                double level = before + (since >= 0 ? first : 0) + (since >= spacing ? second : 0);
                int ahead = Math.Max(0,since-spacing);
                for (int k = 0; k < sets.Length; k++)
                {
                    double noise = ripple * (k is 2 or 3 ? .070 : .009);
                    double tail = k switch
                    {
                        1 or 3 => ahead * rate,
                        4 => ahead >= duration ? -first-second : 0,
                        5 => (ahead / stepSpan)*stepSpan*rate,
                        _ => 0
                    };
                    sets[k].Add(new(at,Math.Min(99.9,level + noise + tail),44));
                }
            }
            for (int k = 0; k < sets.Length; k++)
            {
                var result = Replay(sets[k],1_000_000 + begin * 1000L - 200,true);
                if (result.FirstCrossing.HasValue != ((k&1)!=0))
                    throw new InvalidOperationException("Unexpected allocation trial crossing.");
                reports[k].Add(result);
            }
        }
        return reports;
    }
}
