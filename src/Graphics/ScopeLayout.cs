using System;
using System.Globalization;

namespace Pulse;

// One set of coordinates for drawing and hit-testing. The traces are sampled
// on the same right-aligned one-second grid, including any empty positions.
internal static class ScopeLayout
{
    internal const int Points = 60;
    internal static readonly HudBlade.Area ResumeButton = new(92, 10, 87, 32);
    internal static readonly HudBlade.Area Detail = new(153, 74, 284, 70);
    internal static readonly HudBlade.Area Fps = new(153, 66, 284, 59);
    internal static readonly HudBlade.Area P99 = new(153, 153, 284, 59);
    internal static readonly HudBlade.Area MinCard = new(18, 191, 236, 66);
    internal static readonly HudBlade.Area MaxCard = new(266, 191, 236, 66);
    internal static readonly HudBlade.Area PeakButton = new(372, 271, 130, 26);
    internal static float Position(int index) => Detail.X + Detail.W * index / (Points - 1);

    // Use the most recent occurrence of a tied extremum. A missing second
    // never supplies a value or a clickable target. This same scan feeds
    // both the label and the mouse action on the displayed snapshot.
    internal static (int Low, int High, int Count) Range(HudBladeFrame f, float[] values)
    {
        int low = -1, high = -1, count = 0;
        for (int i = 0; i < Points; i++)
        {
            float value = values[i];
            if (!float.IsFinite(value) || f.Times[i] <= 0) continue;
            if (low < 0 || value <= values[low]) low = i;
            if (high < 0 || value >= values[high]) high = i;
            count++;
        }
        return (low, high, count);
    }

    internal static int JumpIndex(HudBladeFrame f, int action)
    {
        if (f.Offline || !f.CanInspect) return -1;
        if (f.Tab == HudBlade.Pacing && action == HudBlade.Peak && f.Notice.Length == 0)
            return Range(f, f.P99History).High;
        if (f.Tab != HudBlade.Metric || !f.Held) return -1;
        return action switch
        {
            HudBlade.Minimum => Range(f, f.History).Low,
            HudBlade.Maximum => Range(f, f.History).High,
            _ => -1
        };
    }

    internal static int Hit(HudBladeFrame f, float x, float y)
    {
        if (f.Offline || !f.CanInspect) return -1;
        if (f.CanResume && ResumeButton.Inside(x, y)) return HudBlade.Resume;
        if (Locate(f.Tab, x, y) >= 0) return HudBlade.Probe;
        int action = PeakButton.Inside(x, y) ? HudBlade.Peak :
            MinCard.Inside(x, y) ? HudBlade.Minimum : MaxCard.Inside(x, y) ? HudBlade.Maximum : -1;
        return action >= 0 && JumpIndex(f, action) >= 0 ? action : -1;
    }

    internal static int Locate(int tab, float x, float y)
    {
        if (tab is not (HudBlade.Metric or HudBlade.Pacing)) return -1;
        var first = tab == HudBlade.Metric ? Detail : Fps;
        var last = tab == HudBlade.Metric ? Detail : P99;
        if (x < first.X - 5 || x > first.X + first.W + 5 || y < first.Y - 6 || y > last.Y + last.H + 8) return -1;
        return Math.Clamp((int)MathF.Round((x - first.X) * (Points - 1) / first.W), 0, Points - 1);
    }

    // Return the size of the first group. Only identify P and E cores when
    // exactly two distinct efficiency classes are available. Do not relabel
    // a third class, or infer a class from a logical processor number.
    internal static int Group(HudBladeFrame f, Span<int> ids)
    {
        int n = Math.Clamp(f.CoreCount, 0, 64);
        int low = 255, high = 0;
        for (int i = 0; i < n; i++)
        {
            ids[i] = i;
            int value = f.CoreEfficiency[i];
            low = Math.Min(low, value);
            high = Math.Max(high, value);
        }
        if (low == high) return n;
        for (int i = 0; i < n; i++)
            if (f.CoreEfficiency[i] != high && f.CoreEfficiency[i] != low) return n;
        int count = 0;
        for (int i = 0; i < n; i++) if (f.CoreEfficiency[i] == high) ids[count++] = i;
        int next = count;
        for (int i = 0; i < n; i++) if (f.CoreEfficiency[i] == low) ids[next++] = i;
        return count;
    }

    internal static HudBlade.Area Cell(int index, int split, int total)
    {
        bool one = split == total, second = index >= split;
        int count = second ? total - split : split;
        int i = second ? index - split : index;
        int rows = Math.Max(1, (count + 15) / 16);
        int cols = Math.Max(1, (count + rows - 1) / rows);
        float pitch = MathF.Min(49, 381f / cols);
        float h = one ? 125 : 55;
        float step = MathF.Min(one ? 74 : 55, h / rows);
        float y = (second ? 205 : 135) + (h - rows * step) * .5f;
        return new(117 + i % cols * pitch, y + i / cols * step, pitch, step);
    }

    internal static int BusiestCore(HudBladeFrame f)
    {
        int best = -1, n = Math.Clamp(f.CoreCount, 0, 64);
        for (int i = 0; i < n; i++)
        {
            float load = f.CoreLoads[i];
            if (f.Parked[i] == 0 && load is > 0 and <= 100 && (best < 0 || load > f.CoreLoads[best]))
                best = i;
        }
        return best;
    }

    internal static int CoreAt(HudBladeFrame f, float x, float y)
    {
        if (f.Tab != HudBlade.Cpu || f.Offline) return -1;
        Span<int> ids = stackalloc int[64];
        int n = Math.Clamp(f.CoreCount, 0, 64), split = Group(f, ids);
        for (int i = 0; i < n; i++)
            if (Cell(i, split, n).Inside(x, y)) return ids[i];
        return -1;
    }

    internal static string Clock(long stamp) => stamp <= 0 || stamp > 253402300799999L ? "" :
        DateTimeOffset.FromUnixTimeMilliseconds(stamp).LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}
