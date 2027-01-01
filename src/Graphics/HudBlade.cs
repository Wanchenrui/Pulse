using System;
using System.Globalization;

namespace Pulse;

// Only populated while the drawer is open. Strings are display data and no
// process handles, command arguments or window titles enter the renderer.
internal sealed class HudBladeFrame
{
    internal int Tab, Hover = -1, Pressed = -1;
    internal bool Pinned, CanProtect, TargetNotice;
    internal bool Offline, Held, CanInspect;
    internal int Cursor = -1, Core = -1;
    internal string Clock = "", Thermal = "";
    internal readonly long[] Times = new long[ScopeLayout.Points];
    internal readonly float[] LowHistory = new float[ScopeLayout.Points];
    internal bool IsInspecting => !Offline && CanInspect && Cursor >= 0 && Cursor < ScopeLayout.Points;
    internal void ResetInspection() { Cursor = Core = -1; Held = CanInspect = false; }
    internal string Notice = "", FeedbackKey = "";
    internal string Metric = "", Value = "", Unit = "", ValueFormat = "0.##";
    internal string[] Details = [];
    internal readonly float[] History = new float[ScopeLayout.Points];
    internal string PowerLabel = "封装功耗";
    internal string Cpu = "", Power = "", Temperature = "", TemperatureSource = "", Frequency = "", PCore = "", ECore = "";
    internal int CoreCount;
    internal readonly float[] CoreLoads = new float[64];
    internal readonly byte[] CoreEfficiency = new byte[64], Parked = new byte[64];
    internal string Fps = "", Low = "", P99 = "", Source = "";
    internal readonly float[] FpsHistory = new float[ScopeLayout.Points], P99History = new float[ScopeLayout.Points];
    internal string Stage = "", Progress = "", Intent = "", Action = "", Outcome = "", Target = "";
    internal string FeedbackCount = "";
    internal string Hint
    {
        get
        {
            // A previous action's confirmation must not cover the worker
            // that the next click would affect. A successful exemption
            // confirmation already includes the selected worker's name.
            if (Pressed == HudBlade.Protect ||
                Hover == HudBlade.Protect && (!CanProtect || !TargetNotice || Notice.Length == 0)) return Target;
            if (Notice.Length != 0) return Notice;
            return Hover switch
            {
                HudBlade.Pin => Pinned ? "取消固定后，仍可用快捷键展开。" : "鼠标移开后保持展开。同屏播放时仍会隐藏。",
                HudBlade.Feedback when Held => "记录点击前 15 秒，不受定格影响。撤回让路并暂停 30 分钟。",
                HudBlade.Feedback => "记录刚才 15 秒，撤回进程让路并暂停 30 分钟。",
                _ => ""
            };
        }
    }
    internal int AlertLevel;
    internal string Warning = "", WarningDetail = "";
}

internal static class HudBlade
{
    public const int Metric = 0, Cpu = 1, Pacing = 2, Brain = 3;
    public const int Close = 4, Feedback = 5, Protect = 6, Pin = 7, Studio = 8, Probe = 9;
    public const int Minimum = 10, Maximum = 11, Peak = 12;
    public static readonly string[] Tabs = ["读数", "处理器", "帧间隔", "调度"];
    internal readonly record struct Area(float X, float Y, float W, float H)
    {
        public bool Inside(float x, float y) => x >= X && x < X + W && y >= Y && y < Y + H;
    }
    public static readonly Area[] Areas = [
        new(184, 10, 60, 32), new(248, 10, 68, 32), new(320, 10, 68, 32), new(392, 10, 60, 32),
        new(472, 10, 32, 32),
        new(16, 310, 142, 34), new(166, 310, 126, 34), new(300, 310, 98, 34), new(406, 310, 98, 34)
    ];

    internal static int Hit(float x, float y, bool canProtect)
    {
        for (int i = 0; i < Areas.Length; i++)
            if (Areas[i].Inside(x, y) && (i != Protect || canProtect)) return i;
        return -1;
    }
}

internal abstract partial class WidgetPainter
{
    private void DrawDrawer(HudBladeFrame f)
    {
        if (f == null) return;
        RegisterMark(14, 26, Alert(f.AlertLevel), .7f);
        Fit(0, "Pulse", Face.Value, 40, 26, 46, ink);
        if (f.Offline)
            Fit(1, "采样中断", Face.Body, 96, 26, 84, Alert(2));
        else if (f.Clock.Length > 0)
        {
            if (f.Held) Box(92, 14, 87, 24, accent, .10f, 6);
            Fit(6, f.Held ? "定格" : "实时", Face.Detail, 96, 26, 26, f.Held ? accent : secondary);
            Fit(1, f.Clock, Face.Caption, 124, 26, 54, f.Held ? accent : secondary);
        }
        Box(1, 51, 518, 1 / scale, secondary, .24f);
        for (int i = 0; i < 4; i++)
        {
            var tab = HudBlade.Areas[i];
            bool selected = i == f.Tab;
            if (selected || f.Hover == i || f.Pressed == i)
                Box(tab.X, tab.Y, tab.W, tab.H, selected ? accent : rail, f.Pressed == i ? .19f : selected ? .11f : .08f, 7);
            if (selected) Box(tab.X + tab.W * .3f, 49.5f, tab.W * .4f, 2, accent, 1, 1);
            Fit(2 + i, HudBlade.Tabs[i], selected ? Face.Title : Face.Body, tab.X, 26, tab.W,
                selected ? accent : f.Hover == i ? ink : secondary, 1);
        }
        if (f.Hover == HudBlade.Close) Box(472, 10, 32, 32, critical, f.Pressed == HudBlade.Close ? .2f : .11f, 7);
        uint close = f.Hover == HudBlade.Close ? critical : secondary;
        Line(483, 21, 493, 31, close, 1.55f);
        Line(483, 31, 493, 21, close, 1.55f);

        if (f.Offline)
        {
            Fit(24, "最近 10 秒没有收到采样", Face.Title, 22, 144, 476, ink, 1);
            Fit(25, "收到新读数后，这里会自动恢复。", Face.Body, 22, 178, 476, secondary, 1);
        }
        else switch (f.Tab)
        {
            case HudBlade.Metric: DrawMetric(f); break;
            case HudBlade.Cpu: DrawCpu(f); break;
            case HudBlade.Pacing: DrawPacing(f); break;
            default: DrawLearning(f); break;
        }

        Box(1, 301, 518, 1 / scale, secondary, .24f);
        string info = f.Hint;
        if (!string.IsNullOrEmpty(info))
        {
            // Replace whole text rows. In the pacing view the old overlay
            // bisected the source name and the 1% Low reading.
            float top = f.Tab == HudBlade.Pacing ? 246 : 261;
            Box(1, top, 518, 301 - top, theme.Base);
            Box(16, top + 3, 488, 295 - top, rail, .09f, 6);
            Fit(20, info, Face.Body, 22, (301 + top) * .5f, 476, ink);
        }
        Button(HudBlade.Feedback, "刚才卡了", f, true);
        Button(HudBlade.Protect, "豁免 30 天", f, f.CanProtect);
        Button(HudBlade.Pin, f.Pinned ? "取消固定" : "固定展开", f, true);
        Button(HudBlade.Studio, "控制台", f, true);
    }

    private void Button(int id, string label, HudBladeFrame f, bool enabled)
    {
        HudBlade.Area a = HudBlade.Areas[id];
        bool hover = enabled && id == f.Hover;
        bool pinned = id == HudBlade.Pin && f.Pinned;
        uint c = id == HudBlade.Feedback ? accent : id == HudBlade.Studio || pinned ? rail : ink;
        float fill = !enabled ? .028f : f.Pressed == id ? .20f : hover ? .14f :
            pinned || id == HudBlade.Studio ? .105f : .055f;
        Box(a.X, a.Y, a.W, a.H, c, fill, 7);
        if (id == HudBlade.Feedback && f.FeedbackKey == "Ctrl+Alt+B")
        {
            Fit(7 + id, label, Face.Body, a.X + 8, 327, 55, c);
            Box(a.X + 66, a.Y + 7, 69, 20, secondary, .10f, 4);
            Fit(21, f.FeedbackKey, Face.Detail, a.X + 67, 327, 67, ink, 1);
        }
        else if (id == HudBlade.Feedback && f.FeedbackKey == "Ctrl+Alt+Shift+B")
        {
            Fit(7 + id, label, Face.Heading, a.X, a.Y + 9, a.W, c, 1);
            Fit(21, f.FeedbackKey, Face.Detail, a.X, a.Y + 25, a.W, secondary, 1);
        }
        else if (id == HudBlade.Studio)
        {
            Fit(7 + id, label, Face.Body, a.X + 12, 327, 52, c, 1);
            float x = a.X + 74;
            Line(x - 4, 331, x + 4, 323, c, 1.3f);
            Line(x - 4, 323, x + 4.6f, 323, c, 1.3f);
            Line(x + 4, 323, x + 4, 331, c, 1.3f);
        }
        else if (pinned)
        {
            Line(a.X + 11, 327, a.X + 15, 331, c, 1.6f);
            Line(a.X + 15, 331, a.X + 22, 323, c, 1.6f);
            Fit(7 + id, label, Face.Body, a.X + 26, 327, 63, c, 1);
        }
        else
        {
            Fit(7 + id, label, Face.Body, a.X, 327, a.W, enabled ? c : secondary, 1);
            if (!enabled) Box(a.X, a.Y, a.W, a.H, theme.Base, .23f, 7);
        }
    }

    private static ReadOnlySpan<char> Reading(Span<char> buffer, float value, string unit = "", string format = "0.##")
    {
        if (!float.IsFinite(value)) return "—";
        if (value != 0 && MathF.Abs(value) < .01f) format = "G3";
        if (!value.TryFormat(buffer, out int end, format, CultureInfo.InvariantCulture)) return "…";
        if (unit is not ("" or "%" or "°C") && end < buffer.Length) buffer[end++] = ' ';
        if (!unit.AsSpan().TryCopyTo(buffer[end..])) return "…";
        return buffer[..(end + unit.Length)];
    }

    private static ReadOnlySpan<char> At(Span<char> buffer, long stamp)
    {
        if (stamp <= 0 || stamp > 253402300799999L) return "该秒缺测";
        var local = DateTimeOffset.FromUnixTimeMilliseconds(stamp).LocalDateTime;
        return local.TryFormat(buffer, out int count, "HH:mm:ss", CultureInfo.InvariantCulture) ? buffer[..count] : "—";
    }

    private static float Ceiling(float[] values, float granularity)
    {
        float high = -1;
        foreach (float value in values) if (float.IsFinite(value)) high = Math.Max(high, value);
        if (high < 0) return 0;
        if (high > 0 && high < 1 && granularity == 1) granularity = high < .1f ? .01f : .1f;
        return Math.Max(granularity, MathF.Ceiling(high / granularity) * granularity);
    }

    private void Lane(HudBladeFrame f, HudBlade.Area plot, float[] history, float max, uint color, int column)
    {
        float x = plot.X, y = plot.Y, w = plot.W, h = plot.H;
        Box(x, y, w, h, color, .035f);
        for (int i = 0; i <= 4; i++)
        {
            float py = y + h * i / 4;
            Line(x, py, x + w, py, secondary, 1 / scale, i is 0 or 4 ? .32f : .16f);
        }
        for (int age = 0; age < ScopeLayout.Points; age += 5)
        {
            bool full = age % 15 == 0;
            float px = ScopeLayout.Position(ScopeLayout.Points - 1 - age);
            if (full) Line(px, y, px, y + h, secondary, 1 / scale, .19f);
            Line(px, y + h, px, y + h + (full ? 4 : 2), secondary, 1 / scale, .55f);
        }
        if (max <= 0)
        {
            Fit(column, "没有可用的采样", Face.Heading, x, y + h / 2, w, secondary, 1);
            return;
        }
        Span<char> buffer = stackalloc char[48];
        Fit(column, Reading(buffer, max), Face.Caption, 442, y, 55, secondary, 2);
        Fit(column + 1, "0", Face.Caption, 442, y + h, 55, secondary, 2);
        float probe = f.IsInspecting ? ScopeLayout.Position(f.Cursor) : 0;
        if (f.IsInspecting) Box(probe - 4, y, 8, h, color, .10f, 3);
        Chart(history, history.Length, x, y, w, h, max, color);
        if (!f.IsInspecting) return;
        Box(MathF.Round(probe * scale) / scale, y - 4, 1 / scale, h + 9, ink, .86f);
        float v = history[f.Cursor];
        if (!float.IsFinite(v)) return;
        float mark = y + h * (1 - Math.Clamp(v / max, 0, 1));
        Dot(probe, mark, 6, color, .18f);
        Dot(probe, mark, 4, theme.Base);
        Dot(probe, mark, 2.6f, color);
    }

    private void TimeScale(float y)
    {
        Fit(90, "−59 秒", Face.Caption, ScopeLayout.Detail.X, y, 56, secondary);
        Fit(91, "−45", Face.Caption, ScopeLayout.Position(14) - 20, y, 40, secondary, 1);
        Fit(92, "−30", Face.Caption, ScopeLayout.Position(29) - 20, y, 40, secondary, 1);
        Fit(93, "−15", Face.Caption, ScopeLayout.Position(44) - 20, y, 40, secondary, 1);
        Fit(94, "0", Face.Caption, ScopeLayout.Position(59) - 10, y, 20, secondary, 1);
    }

    private void DrawMetric(HudBladeFrame f)
    {
        Span<char> buffer = stackalloc char[64];
        float max = Ceiling(f.History, 1);
        bool reading = f.IsInspecting && max > 0;
        float width = max > 0 ? 122 : 474;
        Fit(26, f.Metric, Face.Title, 22, 81, width, secondary);
        ReadOnlySpan<char> value = reading ? Reading(buffer, f.History[f.Cursor], f.Unit, f.ValueFormat) : f.Value;
        Face face = Measure(27, value, Face.Big) <= width ? Face.Big :
            Measure(27, value, Face.Value) <= width ? Face.Value : Face.Compact;
        Fit(27, value, face, 22, 115, width, reading ? accent : ink);
        if (max > 0)
        {
            Lane(f, ScopeLayout.Detail, f.History, max, accent, 29);
            TimeScale(160);
            if (reading) CursorStamp(f, 28, 155);
            else Fit(28, "指向曲线读数", Face.Detail, 22, 155, 118, secondary);
        }
        Box(21, 182, 478, 1 / scale, secondary, .24f);
        if (reading)
        {
            var (min, high, count) = ScopeLayout.Range(f, f.History);
            if (count > 0)
            {
                Extremum(31, "最低", f, min, ScopeLayout.MinCard, HudBlade.Minimum, rail);
                Extremum(34, "最高", f, high, ScopeLayout.MaxCard, HudBlade.Maximum, accent);
            }
            Fit(37, f.Held ? "拖动或 Ctrl+滚轮查值，单击曲线回到实时。" : "单击曲线定格，可定位最高和最低值。", Face.Detail, 22, 279, 294, secondary);
            Fit(38, Reading(buffer, count, "个有效读数"), Face.Detail, 320, 279, 177, secondary, 2);
            return;
        }
        if (f.Details.Length == 0) Fit(31, "这项指标没有附加读数。", Face.Body, 22, 216, 475, secondary);
        for (int i = 0; i < Math.Min(f.Details.Length, 4); i++)
            Fit(31 + i, f.Details[i], Face.Body, 22, 202 + i * 25, 476, i == 0 ? ink : secondary);
    }

    private void CursorStamp(HudBladeFrame f, int col, float y)
    {
        Span<char> buffer = stackalloc char[12];
        Fit(col, "选中", Face.Detail, 22, y, 30, secondary);
        Fit(95, At(buffer, f.Times[f.Cursor]), Face.Caption, 55, y, 84, accent);
    }

    private void Extremum(int col, string label, HudBladeFrame f, int i, HudBlade.Area a, int id, uint tone)
    {
        Span<char> buffer = stackalloc char[64];
        bool chosen = i == f.Cursor;
        float x = a.X + 12;
        Box(a.X, a.Y, a.W, a.H, tone, f.Pressed == id ? .17f : f.Hover == id ? .13f : chosen ? .10f : .055f, 8);
        Fit(col, label, Face.Heading, x, 209, 39, tone);
        Fit(col + 1, At(buffer, f.Times[i]), Face.Caption, x + 42, 209, 110, secondary);
        Fit(col + 2, Reading(buffer, f.History[i], f.Unit, f.ValueFormat), Face.Value, x, 234, 190, ink);
        if (f.Held && !chosen) Chevron(a, tone);
        if (f.Held && chosen)
        {
            float right = a.X + a.W;
            Line(right - 20, 224, right - 16, 228, tone, 1.6f);
            Line(right - 16, 228, right - 9, 220, tone, 1.6f);
        }
    }

    private void Chevron(HudBlade.Area a, uint tone)
    {
        float x = a.X + a.W - 13, y = a.Y + a.H / 2;
        Line(x - 2, y - 4, x + 2, y, tone, 1.35f);
        Line(x + 2, y, x - 2, y + 4, tone, 1.35f);
    }

    private void Kpi(int slot, string label, string value, float x, float w)
    {
        Fit(40 + slot * 2, label, Face.Heading, x, 73, w, secondary);
        Fit(41 + slot * 2, value, Face.Value, x, 99, w, ink);
    }

    private static class CoreLabels
    {
        internal static readonly string[] All = Array.ConvertAll(Enumerable.Range(0, 64).ToArray(),
            id => id.ToString("00", CultureInfo.InvariantCulture));
    }

    private void DrawCpu(HudBladeFrame f)
    {
        for (int i = 0; i < 3; i++) Box(131 + i * 123, 68, 1 / scale, 36, secondary, .20f);
        Kpi(0, "总占用", f.Cpu, 22, 102);
        Kpi(1, "CPU 封装温度", f.Temperature, 145, 105);
        Kpi(2, f.PowerLabel, f.Power, 268, 112);
        Kpi(3, "最高频率", f.Frequency, 390, 109);
        Box(21, 121, 478, 1 / scale, secondary, .32f);
        int n = Math.Clamp(f.CoreCount, 0, 64);
        if (n == 0)
        {
            Fit(50, "还没有逐核读数", Face.Body, 25, 207, 470, secondary, 1);
            Fit(57, f.TemperatureSource, Face.Detail, 22, 282, 476, secondary);
            return;
        }
        Span<int> ids = stackalloc int[64];
        int split = ScopeLayout.Group(f, ids);
        bool showHint = f.TemperatureSource.Length == 0 || Measure(57, f.TemperatureSource, Face.Detail) < 215;
        int busiest = showHint && f.Core < 0 ? ScopeLayout.BusiestCore(f) : -1;
        if (split == n)
        {
            Fit(50, "逻辑处理器", Face.Heading, 22, 186, 90, secondary);
            Fit(51, f.Cpu, Face.Value, 22, 211, 90, accent);
        }
        else
        {
            Fit(50, "性能核  P", Face.Heading, 22, 150, 85, secondary);
            Fit(51, f.PCore, Face.Value, 22, 174, 90, accent);
            Fit(52, "能效核  E", Face.Heading, 22, 220, 85, secondary);
            Fit(53, f.ECore, Face.Value, 22, 244, 90, rail);
        }
        for (int i = 0; i < n; i++)
        {
            int id = ids[i];
            var a = ScopeLayout.Cell(i, split, n);
            uint color = i < split ? accent : rail;
            bool label = a.H >= 42, parked = f.Parked[id] != 0, hover = f.Core == id;
            float mid = a.X + a.W * .5f;
            float left = a.X + 2, w = a.W - 4, h = a.H - (label ? 19 : 3);
            float y = a.Y + 1, load = f.CoreLoads[id];
            if (hover) Box(a.X, a.Y - 2, a.W, a.H + 4, color, .17f, 4);
            Box(left, y, w, h, secondary, .10f, 2);
            if (parked) Dot(mid, y + h * .5f, 2.1f, secondary);
            else if (float.IsFinite(load))
            {
                float fill = Math.Clamp(load / 100, 0, 1) * h;
                if (fill > 0) Box(left, y + h - fill, w, fill, color, hover ? 1 : .78f, MathF.Min(fill / 2, 2));
                Box(left, y + h - Math.Max(fill, 1 / scale), w, 1 / scale, color);
            }
            else Box(mid - 3, y + h / 2, 6, 1, secondary);
            // The top marker must not collide with processor numbers on
            // the preceding row when a single class wraps to two rows.
            if (id == busiest && label && (split != n || n <= 16))
            {
                Line(mid - 3, y - 6, mid, y - 3, color, 1.5f);
                Line(mid, y - 3, mid + 3, y - 6, color, 1.5f);
            }
            else if (id == busiest) Box(a.X, a.Y, 1.5f, a.H, color, 1, .75f);
            if (label) Fit(100 + id, CoreLabels.All[id], Face.Unit, a.X, y + h + 11, a.W, hover ? ink : id == busiest ? color : secondary, 1);
        }
        if ((uint)f.Core < (uint)n)
        {
            int id = f.Core;
            Span<char> buffer = stackalloc char[32];
            ReadOnlySpan<char> value = f.Parked[id] != 0 ? "已停泊" : !float.IsFinite(f.CoreLoads[id]) ? "缺测" :
                Reading(buffer, f.CoreLoads[id], "%", "0.#");
            Fit(56, "逻辑处理器", Face.Body, 22, 282, 70, ink);
            Fit(54, CoreLabels.All[id], Face.Compact, 94, 282, 22, ink);
            Fit(55, value, Face.Title, 126, 282, 67, ink);
            Fit(57, f.TemperatureSource, Face.Detail, 195, 282, 175, secondary, 2);
        }
        else
        {
            if (busiest >= 0)
            {
                Span<char> buffer = stackalloc char[32];
                Fit(56, "最忙", Face.Detail, 22, 282, 28, secondary);
                Fit(54, CoreLabels.All[busiest], Face.Compact, 54, 282, 19, ink);
                Fit(55, "号", Face.Detail, 74, 282, 17, secondary);
                Fit(96, Reading(buffer, f.CoreLoads[busiest], "%", "0.#"), Face.Compact, 94, 282, 58, ink);
            }
            else if (showHint) Fit(56, "指向一格查看占用", Face.Detail, 22, 282, 126, secondary);
            if (f.TemperatureSource.Length > 0)
                Fit(57, f.TemperatureSource, Face.Detail, showHint ? 155 : 22, 282, showHint ? 215 : 348, secondary, showHint ? 2 : 0);
        }
        Dot(383, 282, 2.1f, secondary);
        Fit(58, "停泊", Face.Detail, 392, 282, 36, secondary);
        Box(444, 282, 6, 1, secondary);
        Fit(59, "缺测", Face.Detail, 456, 282, 40, secondary);
    }

    private void DrawPacing(HudBladeFrame f)
    {
        Span<char> buffer = stackalloc char[64];
        bool reading = f.IsInspecting;
        Fit(60, "前台提交   FPS", Face.Heading, 22, 79, 120, secondary);
        Fit(61, reading ? Reading(buffer, f.FpsHistory[f.Cursor]) : f.Fps, Face.Big, 22, 107, 120, reading ? accent : ink);
        Fit(64, "间隔 P99   ms", Face.Heading, 22, 166, 120, secondary);
        Fit(65, reading ? Reading(buffer, f.P99History[f.Cursor]) : f.P99, Face.Big, 22, 194, 120, reading ? rail : ink);
        Lane(f, ScopeLayout.Fps, f.FpsHistory, Ceiling(f.FpsHistory, 10), accent, 62);
        Lane(f, ScopeLayout.P99, f.P99History, Ceiling(f.P99History, 2), rail, 66);
        TimeScale(228);
        if (reading) CursorStamp(f, 71, 228);
        else Fit(71, "近 1 分钟", Face.Detail, 22, 228, 115, secondary);
        Box(21, 244, 478, 1 / scale, secondary, .32f);
        Fit(68, f.Source, Face.Body, 22, 260, 284, secondary);
        if (reading)
        {
            float low = Fit(69, Reading(buffer, f.LowHistory[f.Cursor], "FPS"), Face.Body, 389, 260, 108, ink, 2);
            Fit(72, "1% Low", Face.Body, 308, 260, 178 - low, secondary, 2);
        }
        else Fit(69, f.Low, Face.Body, 308, 260, 189, ink, 2);
        int peak = ScopeLayout.JumpIndex(f, HudBlade.Peak);
        bool atPeak = peak >= 0 && f.Held && f.Cursor == peak;
        string hint = !f.CanInspect ? "收到前台应用的提交事件后，这里会显示曲线。" :
            atPeak ? "已定位 P99 最高点。拖动或 Ctrl+滚轮逐秒对照。" :
            f.Held ? "拖动或 Ctrl+滚轮逐秒对照。单击曲线回到实时。" :
            reading ? "两条曲线对应同一秒。单击定格。" : "指向曲线对照同一秒的读数。断线处缺测。";
        Fit(70, hint, Face.Detail, 22, 284, 340, secondary);
        if (peak < 0) return;
        var a = ScopeLayout.PeakButton;
        Box(a.X, a.Y, a.W, a.H, rail, f.Pressed == HudBlade.Peak ? .19f : f.Hover == HudBlade.Peak ? .14f : .08f, 6);
        Fit(73, atPeak ? "回到实时" : "定位 P99 最高点", Face.Heading, a.X, 284, a.W - 10, rail, 1);
        Chevron(a, rail);
    }

    private void DrawLearning(HudBladeFrame f)
    {
        Fit(75, f.Stage, Face.Title, 22, 70, 340, ink);
        Fit(86, f.FeedbackCount, Face.Detail, 366, 70, 132, secondary, 2);
        Fit(76, f.Progress, Face.Detail, 22, 94, 476, secondary);
        Explain("动作", f.Action, 112, 77, accent);
        Explain("依据", f.Intent, 148, 79, secondary);
        Explain("复核", f.Outcome, 184, 81, rail);
        if (f.Warning.Length != 0 && f.WarningDetail.Length == 0)
            Explain("预警", f.Warning, 220, 83, Alert(f.AlertLevel), true);
        else if (f.Warning.Length != 0)
            Explain(f.Warning, f.WarningDetail, 220, 83, Alert(f.AlertLevel), true);
        else Explain("温控", f.Thermal, 220, 83, secondary);
        Fit(85, f.Target, Face.Detail, 22, 279, 476, f.CanProtect ? ink : secondary);
    }

    private void Explain(string name, string value, float y, int col, uint c, bool warning = false)
    {
        float indent = Math.Clamp(Measure(col, name, Face.Heading) + 26, 68, 144);
        if (warning) Box(16, y + 1, 488, 34, c, .085f, 7);
        else if (y > 112) Box(22 + indent, y, 476 - indent, 1 / scale, secondary, .15f);
        Box(20, y + 6, indent - 12, 24, c, .09f, 6);
        Fit(col, name, Face.Heading, 23, y + 18, indent - 18, c, 1);
        Fit(col + 1, value, Face.Body, 22 + indent, y + 18, 476 - indent, ink);
    }
}
