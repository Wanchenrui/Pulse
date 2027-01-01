namespace Pulse;

static unsafe partial class Shell
{
    static PillReading ReadPill(string id, Sample sample)
    {
        string label = Profile.PillLabel(id);
        if (label == null) return PillReading.Missing("—");
        if (id == "clock")
        {
            if (sample.Time <= 0 || sample.Time > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                return PillReading.Missing(label);
            var local = DateTimeOffset.FromUnixTimeMilliseconds(sample.Time).LocalDateTime;
            return new(label, "", local.Hour * 60 + local.Minute, -1, PillNotation.Clock);
        }
        var metric = Catalog.All[Catalog.Map[id]];
        if (metric.Frame && !Catalog.CanShowFrames(sample)) return PillReading.Missing(label);
        double value = metric.Get(sample);
        string unit = metric.Unit;
        if (!double.IsFinite(value) || value < 0 && unit != "°C" || value < -273.15)
            return PillReading.Missing(label);
        if (unit == "%") return PillReading.Percent(label, ValueBucket(value));

        // Load and capacity have different denominators. A valid quantity can
        // be shown even if the installed size is unknown, without a false dial.
        double max = metric.Max;
        if (id is "available" or "vram")
        {
            max = id == "available" ? sample.Total : sample.VramTotal;
            if (value < 1) { value *= 1024; max *= 1024; unit = "MiB"; }
            else if (value >= 1024) { value /= 1024; max /= 1024; unit = "TiB"; }
        }
        else if (id is "down" or "up")
        {
            // A network link has no fixed capacity in the sensor contract.
            if (value >= 1024) { value /= 1024; unit = "MiB/s"; }
            if (value >= 1024) { value /= 1024; unit = "GiB/s"; }
            if (value >= 1024) { value /= 1024; unit = "TiB/s"; }
        }
        else if (id == "fps") unit = ""; // Already part of the short label.

        bool fractional = value < 100 && unit is "GiB" or "TiB" or "MiB/s" or "GiB/s" or "TiB/s" or "ms";
        int dial = double.IsFinite(max) && max > 0 ? 0 : -1;
        if (value > 9999)
            return new(label, unit, 0, dial < 0 ? -1 : 100, PillNotation.OverLimit);
        if (value > 0 && value < (fractional ? .1 : 1))
            return new(label, unit, 0, dial, fractional ? PillNotation.UnderTenth : PillNotation.UnderOne);
        int tenths = fractional ? (int)Math.Floor(value * 10 + .5) : (int)Math.Floor(value + .5) * 10;
        if (dial >= 0) dial = (int)Math.Round(Math.Clamp(tenths * 10d / max, 0, 100));
        return new(label, unit, tenths, dial);
    }

    static bool PillChanged(string id, Sample old, Sample next, ref bool immediate)
    {
        var a = ReadPill(id, old);
        var b = ReadPill(id, next);
        if (a == b) return false;
        // Missing or restored samples, scale changes and the minute rollover
        // must not wait for the normal low-frequency compact repaint.
        immediate |= a.Measured != b.Measured || a.Unit != b.Unit ||
            (a.Dial < 0) != (b.Dial < 0) || b.Notation == PillNotation.Clock;
        return true;
    }
}
