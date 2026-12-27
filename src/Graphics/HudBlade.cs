using System;
using System.Globalization;

namespace Pulse;

// Only populated while the drawer is open. Strings are display data and no
// process handles, command arguments or window titles enter the renderer.
internal sealed class HudBladeFrame
{
    internal int Tab, Hover = -1, Pressed = -1;
    internal bool Pinned, CanProtect;
    internal string Notice = "", FeedbackKey = "";
    internal string Metric = "", Value = "", Unit = "";
    internal string[] Details = [];
    internal readonly float[] History = new float[60];
    internal string Cpu = "", Power = "", Temperature = "", Frequency = "", PCore = "", ECore = "";
    internal int CoreCount;
    internal readonly float[] CoreLoads = new float[64];
    internal readonly byte[] CoreEfficiency = new byte[64], Parked = new byte[64];
    internal string Fps = "", Low = "", P99 = "", Source = "";
    internal readonly float[] FpsHistory = new float[60], P99History = new float[60];
    internal string Stage = "", Progress = "", Intent = "", Action = "", Outcome = "", Target = "";
    internal int AlertLevel;
}

internal static class HudBlade
{
    public const int Metric = 0, Cpu = 1, Pacing = 2, Brain = 3;
    public const int Close = 4, Feedback = 5, Protect = 6, Pin = 7, Studio = 8;
    public static readonly string[] Tabs = ["详情", "处理器", "流畅度", "调度"];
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
        WaveMark(21, 26, Alert(f.AlertLevel));
        Fit(0, "Pulse", Face.Title, 46, 26, 50, ink);
        Fit(1, "4", Face.Caption, 89, 26, 18, accent);
        for (int i = 0; i < 4; i++)
        {
            var tab = HudBlade.Areas[i];
            bool selected = i == f.Tab;
            if (selected || f.Hover == i)
                Box(tab.X, tab.Y, tab.W, tab.H, selected ? accent : rail, selected ? .14f : .09f, 10);
            Fit(2 + i, HudBlade.Tabs[i], Face.Body, tab.X, 26, tab.W, selected ? accent : secondary, 1);
        }
        if (f.Hover == HudBlade.Close) Box(472, 10, 32, 32, critical, .15f, 10);
        uint close = f.Hover == HudBlade.Close ? critical : secondary;
        Line(483, 21, 493, 31, close, 1.55f);
        Line(483, 31, 493, 21, close, 1.55f);
        switch (f.Tab)
        {
            case HudBlade.Metric: DrawMetric(f); break;
            case HudBlade.Cpu: DrawCpu(f); break;
            case HudBlade.Pacing: DrawPacing(f); break;
            default: DrawLearning(f); break;
        }

        if (!string.IsNullOrEmpty(f.Notice) || f.Hover == HudBlade.Feedback || f.Hover == HudBlade.Protect)
        {
            Box(15, 267, 490, 34, theme.Base, 1, 9);
            Box(15, 267, 490, 34, accent, .12f, 9);
            string info = f.Notice != "" ? f.Notice : f.Hover == HudBlade.Protect ? f.Target :
                "撤销最近调度并记录这次卡顿    " + f.FeedbackKey;
            Fit(20, info, Face.Body, 29, 284, 461, accent);
        }
        Button(HudBlade.Feedback, "刚才卡了 · 回退", f, true);
        Button(HudBlade.Protect, "豁免最近目标", f, f.CanProtect);
        Button(HudBlade.Pin, f.Pinned ? "取消固定" : "固定展开", f, true);
        Button(HudBlade.Studio, "控制台", f, true);
    }

    private void Button(int id, string label, HudBladeFrame f, bool enabled)
    {
        HudBlade.Area a = HudBlade.Areas[id];
        bool hover = enabled && id == f.Hover;
        uint c = id == HudBlade.Feedback ? accent : id == HudBlade.Studio ? rail : ink;
        float alpha = !enabled ? .04f : f.Pressed == id ? .28f : hover ? .21f : id == HudBlade.Feedback ? .135f : .065f;
        Box(a.X, a.Y, a.W, a.H, c, alpha, 10);
        if (id == HudBlade.Feedback && f.FeedbackKey == "Ctrl+Alt+B")
        {
            Fit(7 + id, "刚才卡了", Face.Body, a.X + 10, a.Y + a.H * .5f, 58, c);
            Box(a.X + 69, a.Y + 6, 65, 22, c, .10f, 6);
            Fit(21, f.FeedbackKey, Face.Detail, a.X + 70, a.Y + a.H * .5f, 63, c, 1);
        }
        else if (id == HudBlade.Feedback && f.FeedbackKey == "Ctrl+Alt+Shift+B")
        {
            Fit(7 + id, label, Face.Heading, a.X, a.Y + 10, a.W, c, 1);
            Fit(21, f.FeedbackKey, Face.Detail, a.X, a.Y + 24, a.W, secondary, 1);
        }
        else Fit(7 + id, label, Face.Body, a.X, a.Y + a.H * .5f, a.W, enabled ? c : secondary, 1);
        if (!enabled) Box(a.X, a.Y, a.W, a.H, theme.Base, .4f, 10);
    }

    private void DrawMetric(HudBladeFrame f)
    {
        Box(16, 56, 488, 128, rail, .067f, 14);
        Fit(26, f.Metric, Face.Title, 33, 79, 174, secondary);
        Fit(27, f.Value, Face.Big, 33, 114, 176, ink);
        Fit(28, "最近 60 秒", Face.Detail, 33, 160, 160, secondary);
        float max = Ceiling(f.History, 1);
        if (max > 0)
        {
            Fit(29, Format(max) + (f.Unit == "" ? "" : " " + f.Unit), Face.Caption, 218, 79, 266, secondary, 2);
            Lane(f.History, 220, 94, 263, 53, max, accent);
            Fit(30, "0", Face.Caption, 220, 160, 264, secondary, 2);
        }
        else Fit(29, "此项暂无数值趋势", Face.Body, 210, 119, 259, secondary, 1);
        if (f.Details.Length == 0) Fit(31, "暂无更多信息", Face.Body, 27, 216, 466, secondary);
        for (int i = 0; i < Math.Min(f.Details.Length, 4); i++)
        {
            float y = 205 + i * 26;
            Fit(31 + i, f.Details[i], Face.Body, 26, y, 469, i == 0 ? ink : secondary);
        }
    }

    private void Kpi(int slot, string label, string value, float x, float w)
    {
        Fit(40 + slot * 2, label, Face.Heading, x, 79, w, secondary);
        Fit(41 + slot * 2, value, Face.Value, x, 104, w, ink);
    }

    private void DrawCpu(HudBladeFrame f)
    {
        Box(16, 56, 488, 69, accent, .062f, 14);
        Kpi(0, "总负载", f.Cpu, 32, 92);
        Kpi(1, "封装温度", f.Temperature, 142, 97);
        Kpi(2, "封装功耗", f.Power, 257, 107);
        Kpi(3, "峰值频率", f.Frequency, 380, 111);

        int n = Math.Clamp(f.CoreCount, 0, 64);
        if (n == 0)
        {
            Fit(50, "等待逻辑处理器采样", Face.Body, 25, 207, 470, secondary, 1);
            return;
        }
        int low = 255, high = 0;
        for (int i = 0; i < n; i++) { low = Math.Min(low, f.CoreEfficiency[i]); high = Math.Max(high, f.CoreEfficiency[i]); }
        Span<int> p = stackalloc int[64], e = stackalloc int[64];
        int np = 0, ne = 0;
        for (int i = 0; i < n; i++)
        {
            if (f.CoreEfficiency[i] == high) p[np++] = i;
            else e[ne++] = i;
        }
        if (ne == 0 || low == high) Heat(f, p[..np], 0, "逻辑处理器", f.Cpu, 143, 113, accent);
        else
        {
            Heat(f, p[..np], 0, "性能核 · P", f.PCore, 143, 58, accent);
            Heat(f, e[..ne], 1, "能效核 · E", f.ECore, 213, 58, rail);
        }
        Fit(56, "每格对应一个逻辑处理器", Face.Detail, 26, 286, 190, secondary);
        Fit(57, "低", Face.Detail, 311, 286, 14, secondary);
        for (int i = 0; i < 6; i++) Box(330 + 12 * i, 282, 10, 8, accent, .12f + i * .17f, 2);
        Fit(58, "高", Face.Detail, 406, 286, 16, secondary);
        Dot(451, 286, 2.4f, secondary);
        Fit(59, "停泊", Face.Detail, 461, 286, 34, secondary);
    }

    private void Heat(HudBladeFrame f, ReadOnlySpan<int> ids, int group, string label, string value,
                      float y, float h, uint color)
    {
        Fit(50 + group * 2, label, Face.Body, 25, y + h / 2 - 11, 90, secondary);
        Fit(51 + group * 2, value, Face.Value, 25, y + h / 2 + 12, 90, color);
        int rows = Math.Max(1, (ids.Length + 15) / 16);
        int cols = Math.Max(1, (ids.Length + rows - 1) / rows);
        float cell = Math.Min(39, 373f / cols), row = Math.Min(40, h / rows);
        float startY = y + (h - rows * row) / 2;
        for (int i = 0; i < ids.Length; i++)
        {
            int id = ids[i];
            float load = f.CoreLoads[id];
            float amount = float.IsFinite(load) ? Math.Clamp(load / 100, 0, 1) : 0;
            float x = 122 + i % cols * cell, top = startY + i / cols * row;
            bool parked = f.Parked[id] != 0;
            Box(x, top, cell - 3, row - 3, secondary, .095f, 5);
            if (parked) Dot(x + (cell - 3) / 2, top + (row - 3) / 2, 2.2f, secondary);
            else if (float.IsFinite(load))
            {
                float fill = Math.Max(2, amount * (row - 3));
                Box(x, top + row - 3 - fill, cell - 3, fill, color, .35f + .6f * amount, Math.Min(5, fill / 2));
            }
        }
    }

    private static string Format(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    private static float Ceiling(float[] values, float granularity)
    {
        float high = -1;
        foreach (float value in values) if (float.IsFinite(value)) high = Math.Max(high, value);
        return high < 0 ? 0 : Math.Max(granularity, MathF.Ceiling(high / granularity) * granularity);
    }

    private void Lane(float[] history, float x, float y, float w, float h, float max, uint c)
    {
        for (int i = 0; i < 3; i++) Line(x, y + h * i / 2, x + w, y + h * i / 2, secondary, .75f, .2f);
        Chart(history, history.Length, x, y + 1, w, h - 2, max, c);
    }

    private void PacingLane(float[] history, string name, string current, float y, float step, uint color, int col)
    {
        float max = Ceiling(history, step);
        Box(16, y, 488, 88, color, .055f, 13);
        Fit(col, name, Face.Heading, 32, y + 25, 116, secondary);
        Fit(col + 1, current, Face.Value, 32, y + 55, 116, ink);
        if (max > 0)
        {
            Lane(history, 153, y + 15, 294, 57, max, color);
            Fit(col + 2, Format(max), Face.Caption, 449, y + 15, 42, secondary, 2);
            Fit(col + 3, "0", Face.Caption, 449, y + 72, 42, secondary, 2);
        }
        else Fit(col + 2, "尚无有效帧样本", Face.Body, 155, y + 44, 312, secondary, 1);
    }

    private void DrawPacing(HudBladeFrame f)
    {
        PacingLane(f.FpsHistory, "呈帧速率 · FPS", f.Fps, 56, 10, accent, 60);
        PacingLane(f.P99History, "帧间隔 P99 · ms", f.P99, 152, 2, rail, 64);
        Fit(68, f.Source, Face.Body, 26, 260, 265, secondary);
        Fit(69, f.Low, Face.Body, 301, 260, 192, ink, 2);
        Fit(70, "最近 60 秒 · 曲线断开处没有有效数据", Face.Detail, 26, 285, 465, secondary);
    }

    private void DrawLearning(HudBladeFrame f)
    {
        Dot(30, 74, 3.2f, accent);
        Fit(75, f.Stage, Face.Title, 42, 74, 208, ink);
        Fit(76, f.Progress, Face.Detail, 251, 74, 242, secondary, 2);
        Explain("当前判断", f.Intent, 96, 77, secondary);
        Explain("调度动作", f.Action, 149, 79, accent);
        Explain("观察结果", f.Outcome, 202, 81, rail);
        Fit(83, f.Target, Face.Body, 26, 278, 467, secondary);
    }

    private void Explain(string name, string value, float y, int col, uint c)
    {
        Box(16, y, 488, 46, c, .072f, 11);
        Fit(col, name, Face.Heading, 30, y + 23, 61, c);
        Fit(col + 1, value, Face.Body, 102, y + 23, 385, ink);
    }
}
