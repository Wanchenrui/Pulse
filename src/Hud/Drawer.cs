using System.Runtime.InteropServices;
using static Pulse.Native;

namespace Pulse;

static unsafe partial class Shell
{
    static nint panel;
    static WidgetPainter panelPainter;
    static readonly HudBladeFrame drawer = new();
    static readonly BarFrame panelFrame = new() { HorizonMode = 3, Drawer = drawer };
    static bool panelOpen, panelShown, panelDirty, overPanel, trackingPanel;
    static long panelReleaseAt = Never, noticeUntil = Never;
    static int panelSlot, panelWheel;
    static string panelMetric = "guard";
    static HudTarget actionTarget, renderedTarget, newTarget;
    // The worker can change while a frame is pending or the mouse is down.
    // Bind the gesture to the target that was actually submitted to this window.
    readonly record struct HudTarget(string Name, string Id)
    {
        internal bool Available => !string.IsNullOrWhiteSpace(Name) && Guid.TryParseExact(Id, "N", out var parsed) && parsed != Guid.Empty;
        internal bool Current => Available && this == Read(App.Latest);
        internal static HudTarget Read(Sample sample) => new(sample.LearningTarget, sample.LearningTargetId);
    }
    static Rect panelRect;

    static void HidePop()
    {
        panelOpen = overPanel = trackingPanel = false;
        panelDirty = false;
        if (drawer.Pressed >= 0) captureUntil = Never;
        drawer.Pressed = drawer.Hover = -1;
        drawer.Notice = "";
        noticeUntil = Never;
        if (panel != 0 && GetCapture() == panel) ReleaseCapture();
        if (panelShown) { ShowWindow(panel, 0); panelShown = false; }
        if (panelPainter is Renderer r) r.CancelDeferred();
        if (panel != 0 && panelReleaseAt == Never) panelReleaseAt = Environment.TickCount64 + HudGeometry.DrawerReleaseMs;
        if (state == HorizonState.Blade) state = HorizonState.Clarity;
    }

    static void DestroyPanel()
    {
        HidePop();
        panelPainter?.Dispose(); panelPainter = null;
        if (panel != 0)
        {
            var h = panel; panel = 0; DestroyWindow(h);
        }
        panelReleaseAt = Never; panelRect = default;
    }

    static void DismissDrawer()
    {
        // The pointer can still be over the close button. Once the window
        // is hidden it no longer receives the leave event that arms collapse.
        HidePop();
        ScheduleHide();
    }

    static int TabForMetric(string id) => id switch
    {
        "guard" or "workers" or "workerCores" or "workerMiB" => HudBlade.Brain,
        "cpu" or "cpuPower" or "cpuTemp" or "cpuMHz" or "pCore" or "eCore" => HudBlade.Cpu,
        "fps" or "low" or "p50" or "p95" or "p99" or "phiStutter" or "spikes" or "hz" or "desktop" => HudBlade.Pacing,
        _ => HudBlade.Metric
    };

    static void OpenBladeForSlot(int index)
    {
        if (hidden || App.Locked || App.Off || Suppress() || page == null) return;
        if (!panelOpen && panel != 0 && (panelPainter is BitmapPainter) != CpuBar) DestroyPanel();
        int i = Math.Clamp(index, 0, page.Slots.Length - 1);
        string id = page.Slots[i].Id;
        if (panelOpen && id == panelMetric && index >= 0)
        {
            HidePop();
            return;
        }
        panelSlot = i; panelMetric = id;
        drawer.Tab = index < 0 ? HudBlade.Brain : TabForMetric(id);
        drawer.Pressed = drawer.Hover = -1;
        panelWheel = 0;
        hideAt = panelReleaseAt = Never;
        foldedPin = false;
        panelOpen = panelDirty = expanded = true;
        dirty = true;
    }

    static void PaintPanel(Settings c, Sample s, Renderer ready)
    {
        long now = Environment.TickCount64;
        if (panelDirty)
        {
            panelDirty = false;
            if (panel == 0)
            {
                panel = CreateWindowExW(CpuBar ? BitmapStyle : Style(lite), Class, "Pulse.Detail", WsPopup, -30000, -30000,
                    HudGeometry.PanelWidth, HudGeometry.PanelHeight, BarWindow, 0, GetModuleHandleW(0), 0);
                if (panel == 0) throw new System.ComponentModel.Win32Exception();
            }
            var work = screens[ScreenId].Work;
            float scale = MathF.Min(dpiScale, MathF.Min((work.W - 12) / (float)HudGeometry.PanelWidth,
                (work.H - rect.H - 20) / (float)HudGeometry.PanelHeight));
            scale = MathF.Max(.5f, scale);
            int w = HudGeometry.Px(HudGeometry.PanelWidth, scale), h = HudGeometry.Px(HudGeometry.PanelHeight, scale);
            int cx = rect.L + rect.W / 2;
            if (panelSlot >= 0 && panelSlot < frame.Count)
                cx = rect.L + frame.Slots[panelSlot].X + frame.Slots[panelSlot].Width / 2;
            int gap = Math.Max(4, HudGeometry.Px(5, scale));
            bool above = rect.B + h + gap > work.B && rect.T - work.T > work.B - rect.B;
            int x = Math.Clamp(cx - w / 2, work.L + 6, Math.Max(work.L + 6, work.R - w - 6));
            int y = Math.Clamp(above ? rect.T - h - gap : rect.B + gap, work.T + 6, Math.Max(work.T + 6, work.B - h - 6));
            if (App.Offscreen) { x = -30000; y = -29200; }
            bool resized = panelRect.W != w || panelRect.H != h;
            if (resized || x != panelRect.L || y != panelRect.T)
            {
                SetWindowPos(panel, -1, x, y, w, h, 0x10);
                panelRect = new(x, y, w, h);
                if (resized) HudRegion.Apply(panel, w, h, HudGeometry.Px(18, scale));
            }
            panelFrame.Width = w; panelFrame.Height = h; panelFrame.DpiScale = scale;
            panelFrame.Theme = page.Theme; panelFrame.Refraction = page.Refraction;
            panelFrame.Remote = s.Remote;
            newTarget = HudTarget.Read(s);
            FillDrawer(c, s);
            panelPainter ??= CpuBar ? new BitmapPainter(panel, bitmapBar) : NewPainter(panel);
            if (!panelShown && !c.ReduceMotion && !s.Remote && panelPainter is Renderer r) r.Enter(above);
            Paint(panelPainter, panelFrame, false);
        }
        else if (panelPainter is Renderer gpu && gpu.LastPresentBusy && (gpu == ready || now >= gpu.RetryDue))
            Paint(gpu, panelFrame, true);

        if (panelPainter != null && panelPainter is not Renderer { LastPresentBusy: true })
        {
            renderedTarget = newTarget;
            if (!panelShown)
            {
                ShowWindow(panel, 4);
                if (panelPainter is BitmapPainter cpu) cpu.RefreshClient(true);
                panelShown = true;
            }
            else if (panelPainter is BitmapPainter cpu) cpu.RefreshClient();
        }
    }

    static string Quantity(double v, string unit, string digits = "0") =>
        double.IsFinite(v) ? Catalog.N(v, digits) + unit : "—";

    static void FillDrawer(Settings c, Sample s)
    {
        var d = drawer;
        d.Pinned = c.Horizon.Pinned;
        d.CanProtect = newTarget.Available;
        d.Target = d.CanProtect ? "最近目标    " + s.LearningTarget : "暂无可豁免的调度目标";
        d.AlertLevel = Math.Max(s.Severity, s.BrainAlert);
        d.FeedbackKey = feedbackKey;
        if (d.Tab == HudBlade.Cpu)
        {
            d.Cpu = Percent(s.Cpu);
            d.Power = Quantity(s.CpuPower, " W");
            d.Temperature = Quantity(s.CpuTemp, "°C");
            d.Frequency = Quantity(s.CpuMHz / 1000, " GHz", "0.##");
            d.PCore = Percent(s.PCore); d.ECore = Percent(s.ECore);
            d.CoreCount = 0;
            if (App.Bus.Plane1Fast.TryRead(out var fast))
            {
                d.CoreCount = Math.Clamp(fast.CoreCount, 0, 64);
                for (int i = 0; i < d.CoreCount; i++)
                {
                    d.CoreLoads[i] = fast.CoreLoads[i];
                    d.CoreEfficiency[i] = fast.CoreEfficiencyClass[i];
                    d.Parked[i] = fast.CoreParked[i];
                }
            }
        }
        else if (d.Tab == HudBlade.Pacing)
        {
            bool valid = s.ForegroundFrames && s.FrameCount > 0;
            d.Fps = valid ? Quantity(s.Fps, "", "0.#") : "—";
            d.P99 = valid ? Quantity(s.P99, "", "0.##") : "—";
            d.Low = "1% Low    " + (valid ? Quantity(s.Low, " FPS", "0.#") : "—");
            d.Source = valid ? s.FrameSource + " · " + s.Backend : "未捕获可归属的画面";
            ReadSeries(d.FpsHistory, "fps", valid);
            ReadSeries(d.P99History, "p99", valid);
        }
        else if (d.Tab == HudBlade.Brain)
        {
            string mode = c.Brain.DryRun ? "仅模拟" : s.Paused ? "已暂停" :
                s.Authority == "Active" ? "自动调度" : "只读";
            d.Stage = mode + " · " + s.LearningStage;
            d.Progress = $"已学习 {s.LearnedWindows} 次 · 反馈 {s.NegativeFeedback} 次";
            d.Intent = string.IsNullOrWhiteSpace(s.LearningReason) ? s.SceneName : s.LearningReason;
            d.Action = s.Paused ? "已暂停后台让路。" : !string.IsNullOrWhiteSpace(s.BrainStatus) ? s.BrainStatus :
                s.Leases == 0 ? "没有调整后台进程。" : $"正在调整 {s.Leases} 个后台进程。";
            d.Outcome = string.IsNullOrWhiteSpace(s.LearningOutcome) ? "暂无可比较的干预结果。" : s.LearningOutcome;
        }
        else
        {
            int i = Catalog.Map[panelMetric];
            var m = Catalog.All[i];
            d.Metric = Catalog.DiskMetricName(m, s);
            d.Unit = m.Unit;
            var cell = panelSlot < frame.Count ? frame.Slots[panelSlot] : null;
            d.Value = cell == null || cell.Value == "—" ? "—" : cell.Value +
                (cell.Unit is "" or "%" or "°C" ? "" : " ") + cell.Unit;
            d.Details = Catalog.Info(panelMetric, s).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ReadSeries(d.History, panelMetric, !m.Frame || s.ForegroundFrames);
            if (m.Unit == "KiB/s" && cell?.Unit == "MiB/s")
            {
                d.Unit = cell.Unit;
                for (int j = 0; j < d.History.Length; j++) d.History[j] /= 1024;
            }
        }
    }

    // The timeline is time-based. A monitor pause or lost sample leaves an
    // actual gap rather than stretching stale samples across the last minute.
    static void ReadSeries(float[] values, string id, bool valid)
    {
        Array.Fill(values, float.NaN);
        if (!valid || !System.Threading.Monitor.TryEnter(App.Gate)) return;
        try
        {
            var board = App.Board;
            var series = board.Fast[Catalog.Map[id]];
            if (series.Count == 0) return;
            long latest = board.Times[(board.Index + 299) % 300];
            for (int i = 0; i < Math.Min(series.Count, 90); i++)
            {
                long elapsed = latest - board.Times[(board.Index + 299 - i) % 300];
                int age = (int)Math.Round(elapsed / 1000.0);
                if (age >= values.Length) break;
                if (age < 0) continue;
                int index = values.Length - 1 - age;
                if (!float.IsFinite(values[index])) values[index] = series.At(i);
            }
        }
        finally { System.Threading.Monitor.Exit(App.Gate); }
    }

    static void PanelNotice(string text)
    {
        if (!panelOpen) return;
        drawer.Notice = text;
        noticeUntil = Environment.TickCount64 + 2200;
        panelDirty = true;
    }

    static void Stutter()
    {
        App.ReportStutter();
        PanelNotice("已提交卡顿反馈和回退请求。");
    }

    static void PanelAction(int hit)
    {
        switch (hit)
        {
            case >= 0 and <= 3:
                drawer.Tab = hit; panelDirty = true;
                break;
            case HudBlade.Close: DismissDrawer(); break;
            case HudBlade.Feedback: Stutter(); break;
            case HudBlade.Protect:
                if (!actionTarget.Current)
                {
                    PanelNotice("调度目标已变化，请核对后再点。");
                    break;
                }
                App.ProtectLastTarget(actionTarget.Id);
                PanelNotice("已提交豁免请求 · " + actionTarget.Name);
                break;
            case HudBlade.Pin: TogglePin(); break;
            case HudBlade.Studio: DismissDrawer(); OpenStudio(); break;
        }
    }

    static nint PanelProc(nint h, uint msg, nuint w, nint l)
    {
        if (msg == 15 && panelPainter is BitmapPainter cpu) { cpu.PaintClient(); return 0; }
        if (msg == 0x84) return panelOpen && !Suppress() ? 1 : -1;
        if (msg == 0x10) { DismissDrawer(); return 0; }
        if (!panelOpen) return DefWindowProcW(h, msg, w, l);
        float scale = panelFrame.DpiScale;
        int Hit() => HudBlade.Hit((short)(l & 0xffff) / scale, (short)((l >> 16) & 0xffff) / scale, drawer.CanProtect);
        switch (msg)
        {
            case 0x200:
                if (!trackingPanel) trackingPanel = Track(h, false);
                overPanel = true; hideAt = Never;
                int hovered = Hit();
                if (hovered != drawer.Hover) { drawer.Hover = hovered; panelDirty = true; }
                return 0;
            case 0x2A3:
                trackingPanel = overPanel = false; drawer.Hover = -1;
                panelWheel = 0;
                if (drawer.Pressed >= 0)
                {
                    drawer.Pressed = -1; captureUntil = Never;
                    if (GetCapture() == h) ReleaseCapture();
                }
                panelDirty = true; ScheduleHide();
                return 0;
            case 0x201:
                if (Suppress()) return 0;
                drawer.Pressed = Hit();
                if (drawer.Pressed >= 0)
                {
                    captureUntil = Environment.TickCount64 + 12000;
                    actionTarget = renderedTarget;
                    SetCapture(h);
                    if (GetCapture() != h) { drawer.Pressed = -1; captureUntil = Never; }
                    panelDirty = true;
                }
                return 0;
            case 0x202:
                int down = drawer.Pressed, up = Hit();
                drawer.Pressed = -1; captureUntil = Never;
                if (GetCapture() == h) ReleaseCapture();
                if (HudGeometry.ReportableClick(down, up, false, Suppress())) PanelAction(up);
                panelDirty = true;
                return 0;
            case 0x1F: case 0x215:
                drawer.Pressed = -1; captureUntil = Never; panelDirty = true; break;
            case 0x20A:
                if (!overPanel || Suppress()) return 0;
                int steps = WheelSteps(ref panelWheel, w);
                if (steps != 0)
                {
                    drawer.Tab = Turn(drawer.Tab, steps, HudBlade.Tabs.Length);
                    panelDirty = true;
                }
                return 0;
            case 0x02E0:
                panelDirty = true; return 0;
        }
        return DefWindowProcW(h, msg, w, l);
    }
}
