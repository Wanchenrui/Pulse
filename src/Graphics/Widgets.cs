using System;

namespace Pulse;

internal abstract partial class WidgetPainter
{
    private uint Alert(int level) => level >= 3 ? critical :
        level >= 1 ? (isLight ? 0x964400u : 0xFFCD62u) : accent;

    // A one-pixel Line straddles two rows at an integral coordinate.
    // Snap both ends and fill a physical pixel instead, on every renderer.
    private float SnapPixel(float dip) => MathF.Round(dip * scale) / scale;
    private void HorizontalRule(float x, float y, float w, uint color, float alpha = 1)
    {
        float left = SnapPixel(x);
        Box(left, SnapPixel(y), SnapPixel(x + w) - left, 1 / scale, color, alpha);
    }
    private void VerticalRule(float x, float y, float h, uint color, float alpha = 1)
    {
        float top = SnapPixel(y);
        Box(SnapPixel(x), top, 1 / scale, SnapPixel(y + h) - top, color, alpha);
    }

    private static bool Han(string text)
    {
        foreach (char c in text) if (c >= '\u2e80' && c <= '\u9fff') return true;
        return false;
    }

    // Ellipsize at a character boundary. Both DirectWrite and the GDI fallback
    // retain their original glyph proportions and use the same measurements.
    private float Fit(int column, ReadOnlySpan<char> text, Face face, float x, float mid, float room, uint color, int align = 0)
    {
        if (room < 3 || text.IsEmpty) return 0;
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
            float w = valid == 0 ? 0 : Measure(column, text[..valid], face);
            if (w + ellipsis <= room) lo = test;
            else hi = test - 1;
        }
        if (lo > 0 && lo < text.Length && char.IsHighSurrogate(text[lo - 1])) lo--;
        float prefix = lo > 0 ? Measure(column, text[..lo], face) : 0;
        x += MathF.Max(0, room - prefix - ellipsis) * align * .5f;
        if (prefix > 0) Text(column, x, mid, prefix, color);
        Text(dots, x + prefix, mid, ellipsis, color);
        return prefix + ellipsis;
    }

    // Same 32 x 24 trace as the application icon. Round each junction
    // explicitly so the small mark also survives 100% grayscale antialiasing.
    private void RegisterMark(float x, float cy, uint color, float k = .70f)
    {
        float r = 1.4f * k;
        float left = x + 2 * k, y = cy + 2 * k;
        Dot(left, y, r, color);
        void To(float a, float b)
        {
            float u = x + a * k, v = cy + (b - 12) * k;
            Line(left, y, u, v, color, 2 * r);
            Dot(u, v, r, color);
            left = u; y = v;
        }
        To(7,14); To(11,4); To(15,4); To(19,20); To(23,12); To(24,12);
        Dot(x + 29 * k, cy, 2.45f * k, color);
    }

    // Align graduations to physical columns. Each major tick spans 50%
    // of the instrument and the needle uses the same rounding as the text.
    private void Dial(float x, float y, float w, float pct, uint color)
    {
        if (!float.IsFinite(pct) || w < 22) return;
        float pixel = 1 / scale;
        float end = MathF.Round((x + w) * scale) * pixel;
        x = MathF.Round(x * scale) * pixel;
        y = MathF.Floor(y * scale) * pixel;
        int divisions = w < 42 ? 4 : 10;
        float at = MathF.Round(x * scale + (end - x) * scale * (Math.Clamp(pct, 0, 100) * .01f)) * pixel;
        Box(x, y, end - x + pixel, pixel, secondary, .34f);
        Box(x, y, at - x, pixel, color, .87f);
        for (int i = 0; i <= divisions; i++)
        {
            bool major = i % (divisions / 2) == 0;
            float pos = MathF.Round((x + (end - x) * i / divisions) * scale) * pixel;
            float length = major ? MathF.Round(2.2f * scale) * pixel : pixel;
            Box(pos, y - length, pixel, length, pos <= at ? color : secondary, major ? .7f : .45f);
        }
        Box(at - pixel * .5f, y - 3, 2 * pixel, 4.4f, color);
    }

    private void CapsuleReading(int column, in PillReading reading, float x, float y, float room, uint channel)
    {
        if (room < 4) return;
        string label = reading.Label;
        Span<char> buffer = stackalloc char[12];
        var digits = buffer[..reading.Format(buffer)];
        if (reading.Measured)
        {
            bool dial = reading.Dial >= 0;
            float mid = dial ? y - 1.5f : y;
            // Leave the original percentage columns and dial geometry intact.
            // Give each smaller type size its own cache entries. A long unit
            // should not evict and reshape its label on every single sample.
            for (int pass = 0; pass < 3; pass++)
            {
                int run = column + pass * Columns;
                Face caption = pass == 0 ? Face.Caption : Face.Narrow;
                Face figures = pass == 0 ? Face.Pill : pass == 1 ? Face.PillSmall : Face.PillTiny;
                Face suffix = pass < 2 ? Face.Unit : Face.PillUnit;
                float a = Measure(run, label, caption);
                float b = Measure(run + 1, digits, figures);
                float u = Measure(run + 2, reading.Unit, suffix);
                float gap = pass == 2 ? 1.25f : 2;
                float valueLeft = reading.Unit == "%" && pass == 0 ? MathF.Max(26, a) : a + gap;
                float available = room - valueLeft - u - (u > 0 ? gap : 0);
                if (b > available) continue;
                Text(run, x, mid, a, channel);
                Text(run + 1, x + valueLeft, mid - .3f, available, ink, 2);
                if (u > 0) Text(run + 2, x + room - u, mid + .5f, u, secondary);
                if (dial) Dial(x, y + 8, room - 1, reading.Dial, channel);
                return;
            }
        }
        // Missing or too narrow: never leave a dial or truncate a quantity.
        Face face = Measure(column, label, Face.Caption) <= 26 ? Face.Caption : Face.Unit;
        Fit(column, label, face, x, y - 1.5f, MathF.Min(26, room), secondary);
        Fit(column + 1, "—", Face.Pill, x + 24, y - 1.5f, room - 24, secondary, 2);
    }

    private void DrawMemoryNotice(BarFrame f, float w, float y, uint signal)
    {
        // Keep the unit and the right edge of the digits still as the balance
        // changes. In a narrow work area, sacrifice the mark before the unit.
        float left = w >= 174 ? 34 : w >= 112 ? 8 : 4;
        float right = w - (w >= 174 ? 28 : 22), room = right - left;
        int first = room >= 124 ? 0 : room >= 100 ? 1 : 2;
        for (int pass = first; pass < 3; pass++)
        {
            Face title = pass == 0 ? Face.Body : pass == 1 ? Face.Heading : Face.Narrow;
            Face figures = pass == 0 ? Face.Value : pass == 1 ? Face.Compact : Face.Narrow;
            Face suffix = pass == 0 ? Face.Caption : pass == 1 ? Face.Unit : Face.Narrow;
            float a = Measure(1, f.CapsuleLabel, title);
            float b = Measure(2, f.CapsuleValue, figures);
            float u = Measure(3, f.CapsuleUnit, suffix);
            float gap = pass == 2 ? 2 : 3.5f;
            if (a + b + u + 2 * gap > room) continue;
            Text(1, left, y, a, signal);
            Text(2, left + a + gap, y - .5f, room - a - u - 2 * gap, ink, 2);
            Text(3, right - u, y + .5f, u, secondary);
            return;
        }
        // Never present a clipped quantity as a smaller, plausible one.
        Fit(1, "内存告急", Face.Narrow, left, y, room, signal);
    }

    private void DrawCapsule(BarFrame f)
    {
        float w = width / scale, y = height / scale / 2;
        uint signal = Alert(f.Severity);
        bool memory = string.IsNullOrEmpty(f.CapsuleSub) && !string.IsNullOrEmpty(f.CapsuleUnit);
        if (w >= (memory ? 174 : 128)) RegisterMark(7, y, signal, .68f);
        if (!string.IsNullOrEmpty(f.CapsuleSub))
            Fit(1, f.CapsuleSub, Face.Body, w >= 128 ? 36 : 8, y, w >= 128 ? w - 65 : w - 30, signal);
        else if (memory)
            DrawMemoryNotice(f, w, y, signal);
        else if (w < 190)
        {
            float left = w < 128 ? 7 : 33;
            CapsuleReading(1, f.PillLeft, left, y, w - left - 26, accent);
        }
        else
        {
            float room = (w - 66) / 2;
            VerticalRule(38 + room, y - 6, 12, secondary, .24f);
            CapsuleReading(1, f.PillLeft, 33, y, room, accent);
            CapsuleReading(4, f.PillRight, 43 + room, y, room, rail);
        }
        if (f.CapsuleHover)
            Box(w - 21, 2, 17, 2 * y - 4, signal, .14f, 5);
        if (f.Severity > 0)
        {
            Box(w - 14, y - 6, 2, 8, signal);
            Dot(w - 13, y + 5, 1.4f, signal);
            return;
        }
        uint arrow = f.CapsuleHover ? accent : secondary;
        float sign = f.BottomAnchored ? -1 : 1;
        Line(w - 17, y - 1.5f * sign, w - 13, y + 2 * sign, arrow, 1.5f);
        Line(w - 13, y + 2 * sign, w - 9, y - 1.5f * sign, arrow, 1.5f);
    }

    private void DrawCell(BarSlot s, int index, int n, float x, float w, int severity)
    {
        if (w < 10) return;
        bool badge = s.Style == "badge" || s.IsGuard && s.Style == "label";
        bool gauge = s.Style == "gauge" && float.IsFinite(s.Percent);
        bool spark = s.Style == "spark" && HistoryCount(s) >= 2;
        bool muted = string.IsNullOrEmpty(s.Value) || s.Value == "—";
        // A badge is a presentation choice. Only the status slot summarizes
        // the entire system, even when another reading also uses that style.
        int level = s.IsGuard ? Math.Max(severity, s.Severity) : s.Severity;
        uint tone = level > 0 ? Alert(level) : s.Channel == 2 ? rail : accent;
        float pad = w >= 94 ? 10 : w >= 75 ? 7 : w >= 56 ? 5 : 3;
        float left = x + (index == 0 ? MathF.Min(w * .13f, 12) : pad);
        float right = x + w - (index == n - 1 ? MathF.Min(w * .12f, 12) : pad);
        float room = MathF.Max(1, right - left);
        if (index > 0) VerticalRule(x, 7, 34, secondary, .25f);
        if (s.Hover || s.Selected || level > 0)
            Box(x + 2, 2, w - 4, 44, tone, s.Selected ? .14f : .095f, 5);
        if (s.Selected)
            Box(x + w * .30f, 45.5f, w * .40f, 1.5f, tone, 1, .75f);
        else if (s.Hover) Box(x + w * .3f, 1.5f, w * .4f, 1.5f, tone, .86f, .75f);
        if (level > 0 && !badge) Dot(x + w - 5, 5, 1.8f, tone);

        string value = muted ? "—" : s.Value;
        string unit = muted ? "" : s.Unit;
        float unitWidth = Measure(2, unit, Face.Unit);
        float gap = unitWidth > 0 ? (unit is "%" or "°C" ? 2 : 3.5f) : 0;
        bool word = Han(value);
        if (s.Style == "number")
        {
            Face font = word ? Face.Title : Face.Big;
            float nw = Measure(1, value, font);
            if (nw + gap + unitWidth > room) { font = Face.Compact; nw = Measure(1, value, font); }
            if (nw + gap + unitWidth <= room)
            {
                float origin = left + (room - nw - gap - unitWidth) * .5f;
                Text(1, origin, 24, nw, muted ? secondary : level > 0 ? tone : ink);
                if (unitWidth > 0) Text(2, origin + nw + gap, 25.5f, unitWidth, secondary);
                return;
            }
        }
        string label = !string.IsNullOrEmpty(s.CompactLabel) && room < 81 ? s.CompactLabel : s.Label;
        float upper = 13.2f;
        uint labelColor = level > 0 ? tone : secondary;
        float labelLeft = left;
        if (badge && room >= 43)
        {
            float title = Measure(0, label, Face.Heading);
            if (title + 22 <= room)
            {
                RegisterMark(left - 1, upper, tone, .5f);
                labelLeft += 21;
            }
            else if (title + 10 <= room)
            {
                Dot(left + 2.5f, upper, 2.4f, tone);
                labelLeft += 10;
            }
        }
        float topRoom = MathF.Max(0, right - labelLeft);
        Face heading = Measure(0, label, Face.Heading) <= topRoom || topRoom >= 54 ? Face.Heading : Face.Narrow;
        float naturalLabel = Measure(0, label, heading);
        bool canChartAbove = spark && topRoom - naturalLabel >= 36;
        bool canStack = s.Style == "stack" && !string.IsNullOrEmpty(s.Sub) &&
            s.Sub != unit && topRoom - naturalLabel >= 24 &&
            Measure(3, s.Sub, Face.Detail) <= topRoom - naturalLabel - 5;
        Fit(0, label, heading, labelLeft, upper, topRoom, labelColor);
        if (canStack)
            Text(3, labelLeft + naturalLabel + 5, upper, topRoom - naturalLabel - 5, secondary, 2);
        if (canChartAbove)
        {
            float sw = MathF.Min(68, topRoom - naturalLabel - 7);
            Chart(s.History, HistoryCount(s), right - sw, 7, sw - 1, 13, 100, tone);
        }
        Face face = word ? Face.Title : Face.Value;
        float numberWidth = Measure(1, value, face);
        if (numberWidth + gap + unitWidth > room)
        {
            face = word ? Face.Body : Face.Compact;
            numberWidth = Measure(1, value, face);
        }
        if (word && numberWidth + gap + unitWidth > room)
        {
            face = Measure(1, value, Face.Heading) <= room || room >= 54 ? Face.Heading : Face.Narrow;
            numberWidth = Measure(1, value, face);
        }
        else if (!word && numberWidth + gap + unitWidth > room)
        {
            face = Face.Caption;
            numberWidth = Measure(1, value, face);
        }
        if (numberWidth + unitWidth + gap > room)
        {
            if (!word && !value.Contains(':') && unitWidth > 0)
            {
                // A dense custom layout can fit the full quantity if the unit
                // gets its own baseline. Reserve the dash for missing data.
                face = Measure(1, value, Face.Compact) <= room ? Face.Compact : Face.Narrow;
                numberWidth = Measure(1, value, face);
                if (numberWidth <= room && unitWidth <= room)
                {
                    Text(1, left, 26.5f, room, level > 0 ? tone : ink);
                    Text(2, left, 39.5f, room, secondary);
                }
                else Fit(1, "…", Face.Body, left, 31, room, secondary);
                return;
            }
            unitWidth = gap = 0;
        }
        if (gauge) Dial(left, 43, room - 1, s.Percent, tone);
        float mid = 31.25f;
        float numberRoom = MathF.Max(0, room - gap - unitWidth);
        float used = Fit(1, value, face, left, mid, numberRoom, muted ? secondary : badge || level > 0 ? tone : ink);
        if (unitWidth > 0) Text(2, left + used + gap, mid + 1.5f, unitWidth + .2f, secondary);
        float remaining = room - used - unitWidth - gap - 5;
        if (spark && !canChartAbove && remaining >= 16)
        {
            float sw = MathF.Min(62, remaining);
            Chart(s.History, HistoryCount(s), right - sw, 24, sw - 1, 15, 100, tone);
        }
    }

    // Connect observed positions without smoothing away short stalls. An
    // isolated sample remains visible and a gap always lifts the pen.
    private void Chart(float[] samples, int count, float x, float y, float w, float h, float max, uint color)
    {
        if (count < 1 || !float.IsFinite(max) || max <= 0 || w <= 0 || h <= 0) return;
        float dx = w / Math.Max(count - 1, 1);
        float prevX = x, prevY = 0;
        bool havePrev = false;
        float stroke = Math.Clamp(theme.Stroke * (w < 70 ? .86f : 1.18f), .8f, 3.2f);
        for (int i = 0; i < count; i++)
        {
            float value = samples[i];
            if (!float.IsFinite(value)) { havePrev = false; continue; }
            float px = x + dx * i;
            float py = y + h * (1 - Math.Clamp(value / max, 0, 1));
            if (havePrev)
            {
                Line(prevX, prevY, px, py, color, stroke, .95f);
                // D2D lines have flat ends. Cover only observed joints to
                // avoid a dotted seam on a nearly flat high-DPI trace.
                if (w >= 70 && i + 1 < count && float.IsFinite(samples[i + 1]))
                    Dot(px, py, stroke * .5f, color, .95f);
            }
            else if (i + 1 == count || !float.IsFinite(samples[i + 1])) Dot(px, py, 1.25f, color);
            prevX = px; prevY = py;
            havePrev = true;
        }
        if (havePrev)
        {
            if (w >= 70) Dot(prevX, prevY, 5f, color, .16f);
            Dot(prevX, prevY, w < 70 ? 1.35f : 2.5f, color);
        }
    }
}
