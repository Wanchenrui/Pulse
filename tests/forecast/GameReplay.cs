namespace Pulse;

// Local diagnostic mode. Read just the commit metric and sampling intervals.
// The numeric PLS1 file has no commit limit, so test three explicit assumptions.
internal static class GameReplay
{
    const int Metrics = 29, CommitIndex = 8;
    internal static object Run(string file)
    {
        var samples = Read(file);
        long start = samples[0].At;
        var intervals = samples.Zip(samples.Skip(1), (a, b) => b.At - a.At).Order().ToList();
        var trials = new List<object>();
        foreach (int limit in new[] { 32, 44, 64 })
            trials.Add(Evaluate(samples, limit, 1, 0));
        foreach (int stride in new[] { 3, 5 })
            for (int phase = 0; phase < stride && phase < samples.Length; phase++)
                trials.Add(Evaluate(samples, 44, stride, phase));

        return new
        {
            format = "PLS1",
            count = samples.Length,
            durationMs = samples[^1].At - start,
            intervalMinMs = intervals.FirstOrDefault(),
            intervalMedianMs = intervals.Count == 0 ? 0 : (intervals[(intervals.Count - 1) / 2] + intervals[intervals.Count / 2]) / 2d,
            intervalMaxMs = intervals.LastOrDefault(),
            note = "Actual sample deltas. Cold start. Commit limit is not recorded. Each trial assumes a constant limit. Subsampling preserves time gaps and never fills missing samples.",
            trials,
            points = samples.Select(t => new
            {
                elapsedMs = t.At - start,
                commitPct = double.IsFinite(t.Used) ? (float?)t.Used : null
            })
        };
    }

    static Tick[] Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        if (reader.ReadInt32() != 0x31534c50 || reader.ReadInt32() != Metrics) throw new InvalidDataException();
        int n = reader.ReadInt32();
        if (n is < 1 or > 300 || stream.Length != 12 + n * (8 + 4 * Metrics)) throw new InvalidDataException();
        var data = new Tick[n];
        for (int i = 0; i < n; i++)
        {
            long at = reader.ReadInt64();
            if (at <= 0 || (i > 0 && (at - data[i - 1].At is < 450 or > 90000))) throw new InvalidDataException();
            stream.Position += 4 * CommitIndex;
            float used = reader.ReadSingle();
            if (used is < 0 or > 100) throw new InvalidDataException();
            stream.Position += 4 * (Metrics - 1 - CommitIndex);
            data[i] = new Tick(at, used, double.NaN);
        }
        return data;
    }

    static object Evaluate(Tick[] data, int limit, int stride, int phase)
    {
        var legacy = new LegacyProjection();
        var trend = new CommitTrend();
        var episode = new CommitEpisode();
        var events = new List<object>();
        var estimates = new List<object>();
        int n = 0, high = 0, previousCount = 0, currentCount = 0;
        long? firstCrossing = null, firstLead = null, lastLead = null;
        long start = data[0].At;
        for (int i = phase; i < data.Length; i += stride)
        {
            n++;
            var tick = data[i] with { Limit = limit };
            long elapsed = tick.At - start;
            if (tick.Used >= 95)
            {
                high++;
                firstCrossing ??= elapsed;
            }
            double previous = legacy.Update(tick);
            double current = trend.Update(tick.At, tick.Used, tick.Limit, false);
            if (Program.Advisory(tick.Used, previous)) previousCount++;
            bool rising = Program.Advisory(tick.Used, current);
            if (rising)
            {
                if (firstCrossing is null)
                {
                    firstLead ??= elapsed;
                    lastLead = elapsed;
                }
                currentCount++;
                estimates.Add(new { elapsedMs = elapsed, seconds = current });
            }
            var change = episode.Update(tick.At, tick.Used, rising);
            if (change != CommitEvent.None) events.Add(new { elapsedMs = elapsed, kind = change.ToString() });
        }
        return new
        {
            assumedLimitGiB = limit,
            stride,
            phase,
            samples = n,
            highPoints = high,
            firstCrossingMs = firstCrossing,
            legacyAdvisoryPoints = previousCount,
            currentAdvisoryPoints = currentCount,
            firstLeadMs = firstCrossing - firstLead,
            lastLeadMs = firstCrossing - lastLead,
            estimates,
            events
        };
    }
}
