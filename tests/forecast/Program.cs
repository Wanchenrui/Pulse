using System.Text.Json;

namespace Pulse;

internal static partial class Program
{
    static int Main(string[] args)
    {
        if (args is ["--game", var file])
        {
            try { PrintJson(GameReplay.Run(file)); return 0; }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.Error.WriteLine("Cannot read a valid PLS1 game snapshot.");
                return 2;
            }
        }
        if (args is ["--cycles"] or ["--cycles", "--json"])
            return EvaluateCycles(args.Length == 2);
        if (args is ["--matched"]) return EvaluatePairs();
        if (args is ["--allocations"]) return CheckAllocations();
        if (args is not ([] or ["--json"]))
        {
            Console.Error.WriteLine("Usage: ForecastTests [--json | --cycles [--json] | --matched | --allocations | --game <last-game.bin>]");
            return 2;
        }

        Contracts.Check();
        var families = new List<Report>();
        var clocks = new List<Report>();
        for (int k = 0; k < Cases.Families.Length; k++)
        {
            var family = new Report(Cases.Families[k]);
            families.Add(family);
            for (int c = 0; c < Cases.Clocks.Length; c++)
            {
                var row = new Report(family.Family, Cases.Clocks[c]);
                clocks.Add(row);
                for (int i = 0; i < Cases.Repeats; i++)
                {
                    var series = Cases.Primary(k, i, c, out var begin);
                    var result = Replay(series, begin, false);
                    row.Add(result);
                    family.Add(result);
                }
            }
        }
        var stress = new List<Report>();
        for (int k = 0; k < Cases.Stress.Length; k++)
        {
            var row = new Report(Cases.Stress[k], "stress");
            stress.Add(row);
            for (int i = 0; i < Cases.StressRepeats; i++)
            {
                var series = Cases.Secondary(k, i, out var begin);
                row.Add(Replay(series, begin, true));
            }
        }
        if (args.Length == 1)
            PrintJson(new { families, clocks, stress });
        else
        {
            Console.WriteLine("Trace counts. Each pair is 4.2/current. The last column counts advisory samples.");
            Console.WriteLine("family                  runs  >=95   no hit+advice   lead>0s   lead>=5s  lead>=15s           samples");
            foreach (var row in families.Concat(stress))
            {
                if (row == stress[0]) Console.WriteLine("-- stress cases --");
                var a = row.Legacy;
                var b = row.Current;
                Console.WriteLine($"{row.Family,-23}{row.Runs,5}{row.Crossings,6}  {a.UncrossedWithAdvice,6}/{b.UncrossedWithAdvice,-6} {a.Early,4}/{b.Early,-4} {a.Early5,4}/{b.Early5,-4} {a.Early15,4}/{b.Early15,-4}  {a.AdvisoryPoints,8}/{b.AdvisoryPoints,-8}");
            }
        }
        return 0;
    }

    static void PrintJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));

    internal static bool Advisory(double used, double seconds) => used is >= 80 and < 95 && seconds is > 0 and < 180;

    static Result Replay(List<Tick> series, long begin, bool warmup)
    {
        var legacy = new LegacyProjection();
        var trend = new CommitTrend();
        var episode = new CommitEpisode();
        var result = new Result(begin);
        foreach (var tick in series)
        {
            double previous = legacy.Update(tick);
            double current = trend.Update(tick.At, tick.Used, tick.Limit, false);
            bool rising = Advisory(tick.Used, current);
            var status = episode.Update(tick.At, tick.Used, rising);
            if (warmup && tick.At < begin) continue;
            result.Samples++;
            if (Advisory(tick.Used, previous)) result.Legacy.Add(new(tick.At, previous));
            if (rising) result.Current.Add(new(tick.At, current));
            if (status == CommitEvent.Rising) result.Rising++;
            if (status == CommitEvent.Reached) result.Reached++;
            if (tick.Used >= 95 && result.FirstCrossing == null)
            {
                result.FirstCrossing = tick.At;
                if (status != CommitEvent.Reached || current != 0)
                    throw new InvalidOperationException("The first observed 95% crossing must escalate in the same sample.");
            }
        }
        return result;
    }

    readonly record struct Estimate(long At, double Seconds);

    sealed class Result(long begin)
    {
        public long Begin { get; } = begin;
        public long? FirstCrossing;
        public int Rising, Reached, Samples;
        public readonly List<Estimate> Legacy = new(), Current = new();
    }

    sealed class Report(string family, string clock = "combined")
    {
        public string Family { get; } = family;
        public string Clock { get; } = clock;
        public int Runs { get; private set; }
        public int Samples { get; private set; }
        public int Crossings { get; private set; }
        public int RisingEvents { get; private set; }
        public int ReachedEvents { get; private set; }
        public Scores Legacy { get; } = new();
        public Scores Current { get; } = new();

        public void Add(Result result)
        {
            Runs++;
            Samples += result.Samples;
            if (result.FirstCrossing.HasValue) Crossings++;
            RisingEvents += result.Rising;
            ReachedEvents += result.Reached;
            Legacy.Add(result, result.Legacy);
            Current.Add(result, result.Current);
        }
    }

    sealed class Scores
    {
        public int AdvisoryPoints { get; private set; }
        public int UncrossedWithAdvice { get; private set; }
        public int Early { get; private set; }
        public int Early5 { get; private set; }
        public int Early15 { get; private set; }
        public int EligiblePredictions => errors.Count;
        public double? MedianAbsErrorSec => Median(errors);
        public double? MedianLeadSec => Median(leads);
        readonly List<double> errors = new(), leads = new();

        static double? Median(List<double> values)
        {
            if (values.Count == 0) return null;
            values.Sort();
            return Math.Round((values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2, 3);
        }

        public void Add(Result trace, List<Estimate> advice)
        {
            AdvisoryPoints += advice.Count;
            if (trace.FirstCrossing is not long target)
            {
                if (advice.Count > 0) UncrossedWithAdvice++;
                return;
            }
            bool first = true;
            foreach (var item in advice)
            {
                // An alarm in the unrelated warm-up or after the first crossing earns no credit.
                if (item.At < trace.Begin || item.At >= target || target - item.At > 180000) continue;
                double lead = (target - item.At) / 1000d;
                errors.Add(Math.Abs(lead - item.Seconds));
                if (!first) continue;
                first = false;
                leads.Add(lead);
                Early++;
                if (lead >= 5) Early5++;
                if (lead >= 15) Early15++;
            }
        }
    }
}
