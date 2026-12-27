using System;

namespace Pulse;

// Geometry decisions live here so the desktop shell and off-screen tests use
// identical thresholds. DirectComposition now evaluates the animation itself.
internal static class HudGeometry
{
    public const int PillWidth = 196, PillHeight = 26, BarHeight = 48;
    public const int PanelWidth = 520, PanelHeight = 360;
    public const int DwellMs = 260, LeaveMs = 400, DrawerReleaseMs = 60000;
    public static int Px(float dip, float scale) => (int)MathF.Round(dip * scale);
    public static int Width(int requested, int items, int available) =>
        Math.Max(1, Math.Min(available, Math.Min(requested, Math.Max(920, items * 82))));

    public static int Anchor(int area, int width, int offset, float scale)
    {
        int free = Math.Max(0, area - width);
        return offset < 0 ? Math.Max(0, free - Px(160, scale)) :
            (int)Math.Round(free * Math.Clamp(offset, 0, 10000) / 10000.0);
    }

    public static int DockOffset(int area, int width, int x)
    {
        int free = area - width;
        return free <= 0 ? 5000 : Math.Clamp((int)Math.Round(x * 10000.0 / free), 0, 10000);
    }

    // The dragged HWND retains its original physical dimensions until release.
    // Preserve snapped edges, otherwise keep the same grip under the pointer.
    internal static int DropPosition(int position, int start, int end, int before, int after, int grip)
    {
        int last = Math.Max(start, end - after);
        if (position <= start) return start;
        if (position + before >= end) return last;
        int nextGrip = (int)Math.Round(grip * (double)after / Math.Max(1, before));
        return Math.Clamp(position + grip - nextGrip, start, last);
    }

    // -1, 0, +1 mean snapped to the leading edge, free, or trailing edge.
    // Enter at 12 DIP and leave at 24 DIP to avoid jitter near a boundary.
    public static int Snap(int value, int min, int max, float scale, ref int latch)
    {
        max = Math.Max(min, max);
        int near = Px(12, scale), far = Px(24, scale);
        int left = Math.Abs(value - min), right = Math.Abs(max - value);
        if (latch == -1 && left <= far) return min;
        if (latch == 1 && right <= far) return max;
        if (left <= near && left <= right) { latch = -1; return min; }
        if (right <= near) { latch = 1; return max; }
        latch = 0;
        return Math.Clamp(value, min, max);
    }

    public static bool HoverToExpand(bool pinned, bool enabled, bool captured, bool hover, bool protectedScreen) =>
        !pinned && enabled && !captured && hover && !protectedScreen;

    public static bool Collapse(bool pinned, bool autoCollapse, bool captured, bool overBar, bool overPanel) =>
        !pinned && autoCollapse && !captured && !overBar && !overPanel;

    public static bool ReportableClick(int pressed, int released, bool dragging, bool protectedScreen) =>
        pressed >= 0 && pressed == released && !dragging && !protectedScreen;

    // Preserve extrema without cubic overshoot, and do not bridge missing samples.
    internal static float Interpolate(float a, float b, float c, float d, float t)
    {
        if (!float.IsFinite(b) || !float.IsFinite(c)) return float.NaN;
        if (!float.IsFinite(a)) a = b;
        if (!float.IsFinite(d)) d = c;
        float value = .5f * (2 * b + t * ((c - a) + t * ((2 * a - 5 * b + 4 * c - d)
            + t * (3 * b - a - 3 * c + d))));
        return Math.Clamp(value, Math.Min(b, c), Math.Max(b, c));
    }
}
