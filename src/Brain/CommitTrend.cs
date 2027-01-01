#nullable enable
using System;
namespace Pulse;

/// <summary>
/// One clock and one advisory forecast for the status text, rule input and audit.
/// The page-priority guard continues to require physical pressure, never this estimate.
/// </summary>
internal sealed class CommitTrend
{
    readonly record struct Reading(long At, double Value);
    readonly Reading[] history = new Reading[128];
    int next, count;
    double lastLimit;
    long lastAt = -1, bucketStart = -1;
    // 4 and 8 are point counts, 20 and 48 use elapsed seconds.
    internal int Window { get; private set; }
    // A plausible rise can still be a repeat of a recent release cycle.
    // This live observation has no ETA and must never enter a rule or actuator.
    internal bool PriorPeak { get; private set; }
    internal double Rate { get; private set; } = double.NaN; // percentage points per second

    internal double Update(long now, double usedPct, double limitGiB, bool sleeping)
    {
        Window = 0;
        Rate = double.NaN;
        PriorPeak = false;
        if (sleeping || now < 0 || !(usedPct is >= 0 and <= 100) || !double.IsFinite(limitGiB) || limitGiB <= 0)
        {
            count = 0;
            lastAt = -1;
            return double.NaN;
        }
        // Pagefile sizing changes both the numerator's scale and the time to the target.
        if (now <= lastAt || now - lastAt > 3500 || Math.Abs(lastLimit - limitGiB) > .001) count = 0;
        lastLimit = limitGiB;
        lastAt = now;
        // An explicit command may cause two full samples in the same second.
        int previous = (next + history.Length - 1) % history.Length;
        if (count > 0 && now - bucketStart < 550)
        {
            history[previous] = new(now, usedPct);
        }
        else
        {
            bucketStart = now;
            history[next] = new(now, usedPct);
            next = (next + 1) % history.Length;
            count = Math.Min(history.Length, count + 1);
        }
        if (usedPct >= 95)
        {
            // A measured crossing ends the prediction window. Neither peak
            // check may carry the old ceiling into the next rising episode.
            count = 0;
            return 0;
        }
        if (usedPct < 65 || count < 4) return double.NaN;
        // Prefer the longer baseline unless the shorter one shows a supported acceleration.
        double rate = 0;
        foreach (int span in (ReadOnlySpan<int>)[48, 20, 8])
        {
            if (count < 8) break;
            double v = Estimate(now, span, usedPct);
            if (!(v > 0) || (95 - usedPct) / v > (span == 8 ? 20.0 : span == 20 ? 80 : 600)) continue;
            if (rate > 0 && v < 1.7 * rate) continue;
            rate = v;
            Window = span;
        }
        double surge = Surge(now,usedPct);
        if (surge > 0 && (95-usedPct) / surge <= 21 && (rate == 0 || surge >= 1.35 * rate))
        {
            Window = 4;
            rate = surge;
        }
        if (Window == 0) return double.NaN;
        // The new rapid path never relaxes the activity/identity checks
        // for memory actions. All estimates are advisory only.
        // A crest followed by a material release can recur during the next allocation cycle.
        // Require a new high before issuing a projection inside a recently observed cycle.
        // A repeated swing is different from a flat high-water mark. The
        // latter alone never blocks an imminent approach (0.7 pp or 10 s).
        if (MatchesPriorSwing(now, usedPct, rate))
        {
            return Withhold(usedPct, rate);
        }
        if (usedPct < 94.3 && (95 - usedPct) / rate > 10)
        {
            double peak = -1;
            long stamp = 0;
            for (int i = Math.Min(count,64) - 1; i >= 0; i--)
            {
                var point = history[(next + history.Length - 1 - i) % history.Length];
                if (point.Value > peak) { peak = point.Value; stamp = point.At; }
                if (now - stamp >= 8000 && peak - point.Value >= .55 && usedPct <= peak + .12)
                {
                    return Withhold(usedPct, rate);
                }
            }
        }

        Rate = rate;
        return Math.Ceiling((95 - usedPct) / rate);
    }

    double Withhold(double current, double slope)
    {
        PriorPeak = current >= 80 && Math.Ceiling((95 - current) / slope) < 180;
        Window = 0;
        return double.NaN;
    }

    double Surge(long now, double current)
    {
        // Short warning for sustained rapid growth. Require three distinct
        // increases, measured per elapsed second. A large single allocation or
        // an isolated rebound cannot justify extrapolating to the threshold.
        const int n = 3;
        Span<double> rates = stackalloc double[n];
        var right = history[(next + history.Length - 1) % history.Length];
        double largest = 0;
        for (int j = 0; j < n; j++)
        {
            var left = history[(next + history.Length - 2 - j) % history.Length];
            long dt = right.At - left.At;
            if (dt is < 550 or > 2600) return 0;
            largest = Math.Max(largest, right.Value - left.Value);
            rates[j] = 1000 * (right.Value - left.Value) / dt;
            if (rates[j] < .11) return 0;
            right = left;
        }
        if (now - right.At < 2300 || current - right.Value < .90 || largest > .55 * (current - right.Value)) return 0;
        rates.Sort();
        double median = rates[n / 2];
        if (rates[n - 1] > 2.4 * median || rates[0] < .17 * median) return 0;
        return Math.Min(median, 1000 * (current - right.Value) / (now - right.At));
    }

    bool MatchesPriorSwing(long now, double current, double speed)
    {
        // A previous ramp followed by a material release at the same or
        // higher level argues against an immediate extrapolation. Compare
        // its fastest multi-sample slope to allow a new, steeper rise.
        double bottom=current, peak=-1, maxRate=0;
        long at=0;
        int below=0;
        for(int i=1;i<count;i++)
        {
            var r=history[(next+history.Length-1-i)%history.Length];
            // A previously observed crossing establishes risk, never a
            // benign ceiling. Do not use it to suppress a later incident.
            if (now - r.At > 110000 || r.Value >= 95) break;
            if(now-r.At>=7000 && r.Value>=current-.08 && r.Value>peak && r.Value-bottom>=.65)
            {
                peak=r.Value;at=r.At;below=0;maxRate=0;
            }
            if(peak>=0 && peak-r.Value>=.075)
            {
                below++;
                if(at-r.At>=2200)maxRate=Math.Max(maxRate,1000*(peak-r.Value)/(at-r.At));
                if(below>=3 && peak-r.Value>=.65 && speed<=1.7*maxRate)return true;
            }
            bottom=Math.Min(bottom,r.Value);
        }
        return false;
    }

    double Estimate(long now, int seconds, double current)
    {
        // Four *disjoint* blocks. A single large allocation may dominate the
        // endpoints but must not stand in for independent periods of growth.
        Span<double> values = stackalloc double[96];
        Span<long> stamps = stackalloc long[96];
        Span<int> lengths = stackalloc int[4];
        lengths.Clear();
        int blockMs = seconds * 250;
        // At short horizons align to the most recent 8 *distinct* samples.
        // Bound the true duration, and fit using actual monotonic timestamps.
        // A 1 ms delay near a second boundary must not lose a sample.
        bool fast = seconds == 8;
        if (fast)
        {
            long span = now - history[(next + history.Length - 8) % history.Length].At;
            if (span is < 5100 or > 9800) return 0;
        }
        double largest = 0, nextLargest = 0, newest = current, variation = 0;
        int rises = 0;
        for (int i = 0; i < count; i++)
        {
            var r = history[(next + history.Length - 1 - i) % history.Length];
            long age = now - r.At;
            if (fast ? i >= 8 : age >= seconds * 1000L) break;
            double step = newest - r.Value;
            variation += Math.Abs(step);
            if (step > .005) rises++;
            if (step > largest) { nextLargest = largest; largest = step; }
            else if (step > nextLargest) nextLargest = step;
            newest = r.Value;
            int k = 3 - (fast ? i / 2 : (int)(age / blockMs));
            if (lengths[k] >= 24) return 0;
            int index = k * 24 + lengths[k]++;
            values[index] = r.Value;
            stamps[index] = r.At;
        }
        Span<double> mid = stackalloc double[4], time = stackalloc double[4];
        for (int k = 0; k < 4; k++)
        {
            int n = lengths[k];
            if (n < Math.Max(2, seconds / 8)) return 0;
            var group = values.Slice(k * 24, n);
            group.Sort();
            mid[k] = (group[(n - 1) / 2] + group[n / 2]) / 2;
            time[k] = ((double)stamps[k * 24] + stamps[k * 24 + n - 1]) / 2000;
        }
        // A step at the midpoint of an even-sized block can look like
        // two equal slopes after taking medians. Check the raw increments too.
        if (rises < 3 || largest > .55 * (current - newest)) return 0;

        // A pair of allocations can lift several block medians without
        // sustained growth. Require a third of the net increase outside
        // those steps over 20 s, or a fifth with 48 s of corroboration.
        if (!fast && largest + nextLargest > (current - newest) * (seconds == 20 ? 2.0 / 3 : .8)) return 0;
        if (fast && (current - newest < .4 || current - newest < .65 * variation)) return 0;
        double rise = mid[3] - mid[0];
        if (rise < .12 || current < mid[3] - Math.Max(.03, rise * .05)) return 0;
        // Verify support on both sides of the window and reject end plateaus,
        // reversals, or most of the net change taking place in a single step.
        double recent = mid[3] - mid[2];
        if (recent < .12 * rise || current < mid[2] || current > mid[3] + .70 * rise) return 0;
        int increasing = 0;
        Span<double> slopes = stackalloc double[6];
        int p = 0;
        for (int j = 1; j < 4; j++)
        {
            double delta = mid[j] - mid[j - 1];
            if (delta > .70 * rise || delta < -.10 * rise) return 0;
            if (delta > .10 * rise) increasing++;
            for (int i = 0; i < j; i++) slopes[p++] = (mid[j] - mid[i]) / (time[j] - time[i]);
        }
        if (increasing < 2) return 0;
        slopes.Sort();
        // The lower median resists a single fast interval. Require the latest
        // interval to sustain at least half the projected speed.
        return Math.Min(slopes[2], 2 * recent / (time[3] - time[2]));
    }
}

internal enum CommitEvent : byte { None, Rising, Reached, Cleared, Interrupted }

/// <summary>De-duplicate one pressure episode without postponing a real 95% edge.</summary>
internal sealed class CommitEpisode
{
    long quiet = -1, last = -1, missing = -1;
    bool reached, wasSleeping;
    internal bool Open { get; private set; }
    internal bool Reached => reached;

    internal CommitEvent Update(long now, double pct, bool rising, bool sleeping = false)
    {
        // A dark or locked display intentionally reduces sampling to every
        // fifteen seconds. Include the first tick on both sides of a transition.
        int maxGap = sleeping || wasSleeping ? 20000 : 6000;
        wasSleeping = sleeping;
        bool broken = last >= 0 && (now < last || now - last > maxGap);
        last = now;
        bool interrupted = broken && Open;
        if (broken)
        {
            quiet = missing = -1;
            Open = reached = false;
        }
        if (!(pct is >= 0 and <= 100))
        {
            quiet = -1;
            if (interrupted) return CommitEvent.Interrupted;
            if (missing < 0) missing = now;
            if (!Open || now - missing < 10000) return CommitEvent.None;
            Open = reached = false;
            return CommitEvent.Interrupted;
        }
        missing = -1;
        if (pct >= 95 || rising)
        {
            quiet = -1;
            bool isNew = !Open;
            Open = true;
            if (pct >= 95 && !reached) { reached = true; return CommitEvent.Reached; }
            return isNew ? CommitEvent.Rising : CommitEvent.None;
        }
        if (!Open) return interrupted ? CommitEvent.Interrupted : CommitEvent.None;
        if (reached && pct > 94) { quiet = -1; return CommitEvent.None; }
        if (quiet < 0) quiet = now;
        if (now - quiet < 20000) return CommitEvent.None;
        Open = reached = false;
        return CommitEvent.Cleared;
    }
}
