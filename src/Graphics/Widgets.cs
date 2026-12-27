using System;

namespace Pulse;

internal abstract partial class WidgetPainter
{
    private uint Alert(int level) => level >= 3 ? critical :
        level >= 1 ? (isLight ? 0xA44803u : 0xFFC073u) : accent;

    private static bool Han(string text)
    {
        foreach (char c in text) if (c >= '\u2e80' && c <= '\u9fff') return true;
        return false;
    }

    // Ellipsize at a character boundary. Both DirectWrite and the GDI fallback
    // retain their original glyph proportions and use the same measurements.
    private float Fit(int column, string text, Face face, float x, float mid, float room, uint color, int align = 0)
    {
        if (room < 3 || string.IsNullOrEmpty(text)) return 0;
        float natural = Measure(column, text, face);
        if (natural <= room)
        {
            Text(column, x, mid, room, color, align);
            return natural;
        }
        int dots = MaxSlots * Columns - 1 - firstRun;
        float ellipsis = Measure(dots, "…", face);
        if (ellipsis > room) return 0;
        int lo = 0, hi = Math.Min(256, text.Length);
        while (lo < hi)
        {
            int test = (lo + hi + 1) / 2;
            int valid = test < text.Length && char.IsHighSurrogate(text[test - 1]) ? test - 1 : test;
            float w = valid == 0 ? 0 : Measure(column, text, face, 0, valid);
            if (w + ellipsis <= room) lo = test;
            else hi = test - 1;
        }
        if (lo > 0 && lo < text.Length && char.IsHighSurrogate(text[lo - 1])) lo--;
        float prefix = lo > 0 ? Measure(column, text, face, 0, lo) : 0;
        x += MathF.Max(0, room - prefix - ellipsis) * align * .5f;
        if (prefix > 0) Text(column, x, mid, prefix, color);
        Text(dots, x + prefix, mid, ellipsis, color);
        return prefix + ellipsis;
    }

    private void WaveMark(float x, float y, uint color)
    {
        Line(x, y, x + 3.4f, y, color, 1.55f);
        Line(x + 3, y, x + 5.4f, y - 5.2f, color, 1.55f);
        Line(x + 5.4f, y - 5.2f, x + 9.2f, y + 5.1f, color, 1.55f);
        Line(x + 9.2f, y + 5.1f, x + 12.2f, y - 1.7f, color, 1.55f);
        Line(x + 12.2f, y - 1.7f, x + 14.3f, y, color, 1.55f);
        Line(x + 14f, y, x + 17, y, color, 1.55f);
    }

    private void DrawCapsule(BarFrame f)
    {
        float w = width / scale, y = height / scale / 2;
        uint signal = Alert(f.Severity);
        if (f.CapsuleHover) Box(2, 2, w - 4, 2 * y - 4, signal, .09f, y - 2);
        WaveMark(11, y, signal);
        if (w < 135)
        {
            Fit(1, "CPU", Face.Caption, 34, y, 24, secondary);
            Fit(2, f.CapsuleLabel, Face.Pill, 61, y, w - 70, ink);
            return;
        }
        if (!string.IsNullOrEmpty(f.CapsuleSub))
        {
            Fit(1, f.CapsuleSub, Face.Body, 37, y, w - 67, signal);
        }
        else
        {
            Fit(1, "CPU", Face.Caption, 37, y, 24, secondary);
            Fit(2, f.CapsuleLabel, Face.Pill, 63, y, 37, ink);
            Fit(3, "GPU", Face.Caption, 106, y, 25, secondary);
            Fit(4, f.CapsuleValue, Face.Pill, 133, y, 37, ink);
        }
        uint arrow = f.CapsuleHover ? accent : secondary;
        float sign = f.BottomAnchored ? -1 : 1;
        Line(w - 20, y - 1.5f * sign, w - 16, y + 2 * sign, arrow, 1.3f);
        Line(w - 16, y + 2 * sign, w - 12, y - 1.5f * sign, arrow, 1.3f);
    }

    private void DrawCell(BarSlot s, int index, int n, float x, float w, int severity)
    {
        if (w < 10) return;
        bool badge = s.Style == "badge";
        bool gauge = s.Style == "gauge";
        bool spark = s.Style == "spark";
        bool muted = string.IsNullOrEmpty(s.Value) || s.Value == "—";
        int level = badge ? Math.Max(severity, s.Severity) : s.Severity;
        uint tone = level > 0 ? Alert(level) : (index % 2 == 0 ? accent : rail);
        float pad = w >= 90 ? 10 : w >= 58 ? 7 : 4;
        float left = x + (index == 0 ? MathF.Min(w * .18f, 15) : pad);
        float right = x + w - (index == n - 1 ? MathF.Min(w * .18f, 15) : pad);
        float room = MathF.Max(1, right - left);
        if (s.Hover || level > 0 || badge)
        {
            Box(x + 3, 4, w - 6, 40, tone, s.Hover ? .15f : level > 0 ? .085f : .06f, 11);
            if (s.Hover) Box(left, 42, room, 1.4f, tone, .88f, .7f);
        }
        if (level > 0 && !badge) Dot(x + w - 7, 10, 2.1f, tone);
        if (s.Style == "number")
        {
            string number = muted ? "—" : s.Value;
            string suffix = muted ? "" : s.Unit;
            float sw = Measure(2, suffix, Face.Unit), suffixGap = sw > 0 ? 2.5f : 0;
            Face font = Han(number) ? Face.Title : Face.Big;
            float nw = Measure(1, number, font);
            if (nw + suffixGap + sw > room) { font = Face.Compact; nw = Measure(1, number, font); }
            if (nw + suffixGap + sw <= room)
            {
                float origin = left + (room - nw - suffixGap - sw) * .5f;
                Text(1, origin, 24, nw, level > 0 ? tone : ink);
                if (sw > 0) Text(2, origin + nw + suffixGap, 25.5f, sw, secondary);
                return;
            }
        }
        string label = !string.IsNullOrEmpty(s.CompactLabel) && room < 81 ? s.CompactLabel : s.Label;
        float upper = 13.8f;
        uint labelColor = level > 0 ? tone : secondary;
        float labelLeft = left;
        if (badge && room >= 48)
        {
            Dot(left + 3, upper, 4.8f, tone, .18f);
            Dot(left + 3, upper, 2.6f, tone);
            labelLeft += 11;
        }
        float topRoom = MathF.Max(0, right - labelLeft);
        float naturalLabel = Measure(0, label, Face.Heading);
        bool canChartAbove = spark && topRoom - naturalLabel >= 30 && HistoryCount(s) >= 2;
        bool canStack = s.Style == "stack" && !string.IsNullOrEmpty(s.Sub) &&
            s.Sub != s.Unit && topRoom - naturalLabel >= 40 &&
            Measure(3, s.Sub, Face.Detail) <= topRoom - naturalLabel - 5;
        Fit(0, label, Face.Heading, labelLeft, upper, topRoom, labelColor);
        if (canStack)
            Text(3, labelLeft + naturalLabel + 5, upper, topRoom - naturalLabel - 5, secondary, 2);
        if (canChartAbove)
        {
            float sw = MathF.Min(42, topRoom - naturalLabel - 6);
            Chart(s.History, HistoryCount(s), right - sw, 8, sw - 1, 12, 100, tone);
        }
        if (gauge && float.IsFinite(s.Percent))
        {
            float gw = Math.Clamp(room - naturalLabel - 8, 0, 40);
            if (gw >= 18)
            {
                Box(right - gw, 12.3f, gw, 3.2f, secondary, .23f, 1.6f);
                Box(right - gw, 12.3f, gw * Math.Clamp(s.Percent * .01f, 0, 1), 3.2f, tone, .93f, 1.6f);
            }
            else
            {
                Box(left, 42, room, 1.6f, secondary, .2f, .8f);
                Box(left, 42, room * Math.Clamp(s.Percent * .01f, 0, 1), 1.6f, tone, .9f, .8f);
            }
        }

        string value = string.IsNullOrEmpty(s.Value) ? "—" : s.Value;
        string unit = muted ? "" : s.Unit;
        float unitWidth = Measure(2, unit, Face.Unit);
        float gap = unitWidth > 0 ? (unit is "%" or "°C" ? 2.5f : 4) : 0;
        bool word = Han(value);
        Face face = word ? Face.Title : Face.Value;
        float numberWidth = Measure(1, value, face);
        if (numberWidth + gap + unitWidth > room)
        {
            face = word ? Face.Body : Face.Compact;
            numberWidth = Measure(1, value, face);
        }
        if (!word && numberWidth + gap + unitWidth > room)
        {
            face = Face.Caption;
            numberWidth = Measure(1, value, face);
        }
        if (numberWidth + unitWidth + gap > room)
        {
            if (!word && !value.Contains(':') && unitWidth > 0)
            {
                // Never present a clipped quantity or an ambiguous partial unit.
                Fit(1, "—", Face.Value, left, 31.8f, room, secondary);
                return;
            }
            unitWidth = gap = 0;
        }
        float numberRoom = MathF.Max(0, room - gap - unitWidth);
        float used = Fit(1, value, face, left, 31.8f, numberRoom, muted ? secondary : badge || level > 0 ? tone : ink);
        if (unitWidth > 0) Text(2, left + used + gap, 33.3f, unitWidth + .2f, secondary);
        float remaining = room - used - unitWidth - gap - 5;
        if (spark && !canChartAbove && remaining >= 16 && HistoryCount(s) >= 2)
        {
            float sw = MathF.Min(40, remaining);
            Chart(s.History, HistoryCount(s), right - sw, 24, sw - 1, 14, 100, tone);
        }
    }

    // Bounded Catmull-Rom interpolation. Missing source data splits the curve
    // and extrema are clamped to the two adjacent observations.
    private void Chart(float[] samples, int count, float x, float y, float w, float h, float max, uint color)
    {
        if (count < 1 || !float.IsFinite(max) || max <= 0 || w <= 0 || h <= 0) return;
        int steps = Math.Clamp((int)MathF.Ceiling(w / Math.Max(count, 1) * .7f), 1, 5);
        float dx = w / Math.Max(count - 1, 1);
        float prevX = x, prevY = 0;
        bool havePrev = false;
        for (int i = 0; i < count; i++)
        {
            float current = samples[i];
            if (!float.IsFinite(current)) { havePrev = false; continue; }
            if (!havePrev)
            {
                prevX = x + dx * i;
                prevY = y + h * (1 - Math.Clamp(current / max, 0, 1));
                if (i + 1 == count || !float.IsFinite(samples[i + 1])) Dot(prevX, prevY, 1.2f, color);
                havePrev = true;
                continue;
            }
            for (int j = 1; j <= steps; j++)
            {
                float t = j / (float)steps;
                float value = steps == 1 ? current : HudGeometry.Interpolate(
                    samples[Math.Max(0, i - 2)], samples[i - 1], current, samples[Math.Min(count - 1, i + 1)], t);
                float px = x + dx * (i - 1 + t);
                float py = y + h * (1 - Math.Clamp(value / max, 0, 1));
                float stroke = w < 60 ? 1.2f : 1.75f;
                if (w >= 80) Line(px, py, px, y + h, color, dx / steps + .2f, .07f);
                Line(prevX, prevY, px, py, color, stroke, .92f);
                prevX = px; prevY = py;
            }
        }
        if (havePrev) Dot(prevX, prevY, w < 60 ? 1.45f : 2.5f, color);
    }
}
