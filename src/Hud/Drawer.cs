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
    static int panelSlot, panelWheel, probeWheel;
    static float probeDownX;
    static bool scrubbing;
    static string panelMetric = "guard";
    static Sample readSample;
    static Settings readConfig;
    static long readTime;
    static bool needsSeries;
    static HudTarget actionTarget, renderedTarget, newTarget;
    static bool protectNeedsReentry;
    // The worker can change while a frame is pending or the mouse is down.
    // Bind the gesture to the target that was actually submitted to this window.
    readonly record struct HudTarget(string Name, string Id, long Generation)
    {
        internal bool Available => !string.IsNullOrWhiteSpace(Name) && Guid.TryParseExact(Id, "N", out var parsed) && parsed != Guid.Empty;
        internal static HudTarget Read(Sample sample) => new(sample.LearningTarget, sample.LearningTargetId, targetGeneration);
        internal bool TryProtect(out string notice)
        {
            var latest = App.Latest;
            if (!FreshForAction(latest))
            {
                notice = "采样中断，收到新读数后再试。";
                return false;
            }
            if (!Available || this != Read(latest))
            {
                notice = "调度目标已变化，请核对后再点。";
                return false;
            }
            App.ProtectLastTarget(Id);
            notice = "已请求豁免 30 天    " + Name;
            return true;
        }
    }
    static Rect panelRect;

    static void HidePop()
    {
        if (panelOpen) dirty = true;
        panelOpen = overPanel = trackingPanel = false;
        panelDirty = false;
        if (drawer.Pressed >= 0) captureUntil = Never;
        drawer.Pressed = drawer.Hover = -1;
        protectNeedsReentry = false;
        ResetReadout();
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

    static void ResetReadout()
    {
        drawer.ResetInspection();
        scrubbing = false;
        probeWheel = 0;
        readSample = null;
        readConfig = null;
        needsSeries = false;
    }

    static void SelectDrawerTab(int tab)
    {
        if (tab != drawer.Tab) ResetReadout();
        drawer.Tab = tab;
        // The wheel can change tabs while the pointer remains on a footer action.
        if (drawer.Hover != HudBlade.Protect) drawer.Hover = -1;
        panelDirty = true;
    }

    static void OpenBladeForSlot(int index, bool readout = false)
    {
        if (hidden || App.Locked || App.Off || Suppress() || page == null) return;
        if (!panelOpen && panel != 0 && (panelPainter is BitmapPainter) != CpuBar) DestroyPanel();
        int i = Math.Clamp(index, 0, page.Slots.Length - 1);
        string id = page.Slots[i].Id;
        if (panelOpen && panelSlot == i && id == panelMetric && index >= 0 && (!readout || drawer.Tab == HudBlade.Metric))
        {
            HidePop();
            return;
        }
        ResetReadout();
        panelSlot = i; panelMetric = id;
        drawer.Tab = index < 0 ? HudBlade.Brain : readout ? HudBlade.Metric : TabForMetric(id);
        drawer.Pressed = drawer.Hover = -1;
        protectNeedsReentry = false;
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
                if (resized) HudRegion.Apply(panel, w, h, HudGeometry.Px(HudGeometry.PanelRadius, scale));
            }
            panelFrame.Width = w; panelFrame.Height = h; panelFrame.DpiScale = scale;
            panelFrame.Theme = page.Theme; panelFrame.Refraction = page.Refraction;
            panelFrame.Remote = s.Remote;
            newTarget = stale ? default : HudTarget.Read(s);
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

    static string MissingFrameReason(Sample s)
    {
        // As in Studio, absence of a submitting window alone does not mean
        // capture is restricted. Require a report from the active backend.
        var backend = s.Backend ?? "";
        return !s.ForegroundFrames && (backend.Contains("受限") || backend.Contains("ETW 停止") || backend.Contains("无法打开"))
            ? "前台帧采集受限" : Catalog.MissingFrames(s);
    }

    static string ThermalReadout(bool enabled, Sample s)
    {
        bool measured = s.CpuTemp is >= 1 and <= 125;
        string value = measured ? $"封装 {s.CpuTemp:0.#}°C    " : "";
        if (!enabled) return value + "自动温控已关闭";
        // RuleBook captures provenance and freshness against the producer clock.
        // A finite reading on the desktop alone does not authorize temperature control.
        if (!s.PackageVerified || s.CpuStamp <= 0 || !measured ||
            s.BrainStatus is "温控只读" or "温控等待读数")
            return s.ThermalGrade > 0 ? $"保留 G{s.ThermalGrade} 保护，等待可信的封装温度" :
                measured ? value + "温控只读" : "缺少可信的封装温度，温控只读";
        return value + $"判断 G{s.ThermalGrade}    {s.CpuSource}";
    }

    static void FillDrawer(Settings c, Sample s)
    {
        var d = drawer;
        d.Pinned = c.Horizon.Pinned;
        // Never arm a newly arrived worker beneath an idle pointer. Even a
        // worker with the same name can belong to a different episode.
        if (newTarget != renderedTarget)
        {
            if (d.TargetNotice) { d.Notice = ""; d.TargetNotice = false; noticeUntil = Never; }
            if (d.Hover == HudBlade.Protect || d.Pressed == HudBlade.Protect)
                protectNeedsReentry = true;
        }
        d.CanProtect = newTarget.Available && !protectNeedsReentry;
        d.Target = stale ? "等采样恢复后再选择程序" :
            !newTarget.Available ? "近期没有可豁免的程序" :
            protectNeedsReentry ? "目标已变化，请移开指针后重新指向    " + newTarget.Name :
            "最近调整    " + newTarget.Name;
        d.AlertLevel = stale ? 2 : Math.Max(s.Severity, s.BrainAlert);
        d.FeedbackKey = feedbackKey;
        d.Offline = stale;
        if (stale) { ResetReadout(); return; }

        // The displayed program and the action target always follow the live
        // snapshot. Only the numerical timeline and its own labels can freeze.
        if (d.Held || d.CanInspect && d.Pressed is HudBlade.Probe or HudBlade.Peak) return;
        if (ReferenceEquals(readSample, s) && readTime == s.Time && ReferenceEquals(readConfig, c) && !needsSeries)
            return;
        readTime = s.Time; readSample = s; readConfig = c;
        d.Clock = ScopeLayout.Clock(s.Time);
        var alert = Catalog.PrimaryAlert(s);
        d.Warning = alert.Label;
        d.WarningDetail = alert.Detail;
        if (d.Tab == HudBlade.Cpu)
        {
            d.Cpu = Percent(s.Cpu);
            d.Power = Quantity(s.CpuPower, " W", "0.#");
            d.PowerLabel = s.CpuPowerSource switch
            {
                CpuPowerPoint.Rapl => "封装功耗 · RAPL",
                CpuPowerPoint.Gadget => "功耗 · HWiNFO",
                _ => "封装功耗"
            };
            d.Temperature = s.CpuTemp is >= 1 and <= 125 ? Quantity(s.CpuTemp, "°C", "0.#") : "—";
            d.TemperatureSource = string.IsNullOrWhiteSpace(s.CpuSource) ? "" :
                d.Temperature == "—" ? s.CpuSource : "温度　" + s.CpuSource;
            d.Frequency = Quantity(s.CpuMHz / 1000, " GHz", "0.##");
            d.PCore = Percent(s.PCore); d.ECore = Percent(s.ECore);
            d.CoreCount = 0;
            if (App.Bus.Plane1Fast.TryRead(out var fast) && (fast.Header.ValidMask & 4) != 0 &&
                fast.CoreSampleQpc > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(fast.CoreSampleQpc).TotalMilliseconds is >= 0 and <= 2500)
            {
                d.CoreCount = Math.Clamp(fast.CoreCount, 0, 64);
                for (int i = 0; i < d.CoreCount; i++)
                {
                    d.CoreLoads[i] = fast.CoreLoads[i];
                    d.CoreEfficiency[i] = fast.CoreEfficiencyClass[i];
                    d.Parked[i] = fast.CoreParked[i];
                }
            }
            if (d.Core >= d.CoreCount) d.Core = -1;
        }
        else if (d.Tab == HudBlade.Pacing)
        {
            bool valid = Catalog.CanShowFrames(s);
            d.FramesUnavailable = !valid;
            d.Fps = valid ? Quantity(s.Fps, "", "0.#") : "—";
            d.P99 = valid ? Quantity(s.P99, "", "0.##") : "—";
            d.Low = "1% Low    " + (valid ? Quantity(s.Low, " FPS", "0.#") : "—");
            d.Source = !valid ? MissingFrameReason(s) : string.IsNullOrWhiteSpace(s.FrameSource) ? "前台应用" :
                string.IsNullOrWhiteSpace(s.Backend) ? s.FrameSource : s.FrameSource + "   " + s.Backend;
            ReadSeries(d, "fps", valid, s.Time, true);
        }
        else if (d.Tab == HudBlade.Brain)
        {
            string mode = s.Authority == "Blocked" ? "只读保护" : s.Paused ? "让路暂停" :
                c.Brain.DryRun ? "仅模拟" : s.Authority == "Active" ? "自动调度" : "只读";
            d.Stage = mode == s.LearningStage || s.LearningStage == "模拟观察" || s.Paused ||
                string.IsNullOrWhiteSpace(s.LearningStage) ? mode : mode + "    " + s.LearningStage;
            d.Progress = $"样本段　自然观测 {s.BaselineWindows}　轻度让路 {s.YieldWindows}　移至能效核 {s.EfficiencyWindows}";
            d.FeedbackCount = $"反馈 {s.NegativeFeedback} 次";
            d.Intent = !string.IsNullOrWhiteSpace(s.CompetitionReason) ? s.CompetitionReason :
                !string.IsNullOrWhiteSpace(s.LearningReason) ? s.LearningReason : s.SceneName;
            if (s.CompetitionRequiredMs > 0)
                d.Intent += $"    {s.CompetitionMs / 1000d:0.#} / {s.CompetitionRequiredMs / 1000d:0.#} 秒";
            d.Action = s.PendingCount > 0 ? $"有 {s.PendingCount} 项恢复操作待核对" :
                s.GovernorActive ? $"后台 CPU 上限 {s.GovernorRatePct}%" :
                s.Leases > 0 ? $"让路 {s.PackingCount}    优先级恢复 {s.AntiHijackCount}    内存保护 {s.ShieldedCount}" :
                s.Paused ? "已暂停进程让路" : "未调整后台进程";
            d.Outcome = !string.IsNullOrWhiteSpace(s.LearningOutcome) ? s.LearningOutcome :
                !c.Brain.Learning ? "未启用本机学习" : s.YieldWindows + s.EfficiencyWindows > 0 ?
                "本轮没有可比较的结果" : "还没有可比较的调整样本";
            d.Thermal = ThermalReadout(c.Brain.Thermal, s);
        }
        else
        {
            var m = Catalog.All[Catalog.Map[panelMetric]];
            d.Metric = Catalog.DiskMetricName(m, s);
            d.Unit = m.Unit == "fps" ? "FPS" : m.Unit;
            d.ValueFormat = panelMetric == "phiStutter" ? "0.###" : "0.##";
            var cell = panelSlot < frame.Count ? frame.Slots[panelSlot] : null;
            if (panelMetric == "guard" && !string.IsNullOrEmpty(cell?.Unit)) d.Metric = cell.Label;
            d.Value = cell == null || cell.Value == "—" ? "—" : cell.Value +
                (cell.Unit is "" or "%" or "°C" ? "" : " ") + cell.Unit;
            // The refresh rate and desktop-compositor series are independent,
            // but their accompanying pacing details still refer to the app.
            bool visible = !m.Frame || Catalog.CanShowFrames(s);
            if (!visible) d.Value = "—";
            d.Details = Catalog.Info(panelMetric, s).Replace(" fps", " FPS", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool valid = panelMetric is not ("clock" or "netTop" or "mic" or "guard" or "limitMask")
                && visible && (!m.MediaFrame || s.MediaPresenterPid > 0);
            ReadSeries(d, panelMetric, valid, s.Time, false);
            if (m.Unit == "KiB/s" && cell?.Unit == "MiB/s")
            {
                d.Unit = cell.Unit;
                for (int j = 0; j < d.History.Length; j++) d.History[j] /= 1024;
            }
            if (panelMetric == "drives" && (s.DiskCount > 1 || double.IsFinite(s.Disk2Temp)))
            {
                d.Metric = "较高盘温";
                d.Value = Quantity(m.Get(s), "°C");
            }
        }
    }

    // All traces in a frame read one ring under one short non-blocking lock.
    // Keep the newest sample per time slot, even if its value is missing. Never
    // join across an older ring epoch or borrow a future sample's timestamp.
    static void ReadSeries(HudBladeFrame d, string id, bool valid, long sampleTime, bool pacing)
    {
        float[] first = pacing ? d.FpsHistory : d.History;
        Array.Fill(first, float.NaN);
        if (pacing) { Array.Fill(d.P99History, float.NaN); Array.Fill(d.LowHistory, float.NaN); }
        Array.Clear(d.Times);
        needsSeries = d.CanInspect = false;
        if (!valid) { d.Cursor = -1; return; }
        if (!System.Threading.Monitor.TryEnter(App.Gate)) { needsSeries = true; return; }
        try
        {
            var board = App.Board;
            var series = board.Fast[Catalog.Map[id]];
            if (series.Count == 0) return;
            const int size = MetricRingBuffer.Size;
            long latest = board.Times[(board.Index + size - 1) % size];
            if (latest != sampleTime) { needsSeries = true; return; }
            var p99 = pacing ? board.Fast[Catalog.Map["p99"]] : null;
            var low = pacing ? board.Fast[Catalog.Map["low"]] : null;
            long previous = long.MaxValue;
            for (int i = 0; i < series.Count; i++)
            {
                long stamp = board.Times[(board.Index + size - 1 - i) % size];
                if (stamp <= 0 || stamp >= previous) break;
                previous = stamp;
                long age = (latest - stamp + 500) / 1000;
                if (age >= first.Length) break;
                int index = first.Length - 1 - (int)age;
                if (d.Times[index] != 0) continue;
                d.Times[index] = stamp;
                first[index] = series.At(i);
                d.CanInspect |= float.IsFinite(first[index]);
                if (!pacing) continue;
                d.P99History[index] = p99.At(i);
                d.LowHistory[index] = low.At(i);
                d.CanInspect |= float.IsFinite(d.P99History[index]);
            }
        }
        finally { System.Threading.Monitor.Exit(App.Gate); }
        if (!d.CanInspect) d.Cursor = -1;
    }

    static void PanelNotice(string text, bool targetNotice = false)
    {
        if (!panelOpen) return;
        drawer.Notice = text;
        drawer.TargetNotice = targetNotice;
        noticeUntil = Environment.TickCount64 + 2200;
        panelDirty = true;
    }

    static void Stutter()
    {
        App.ReportStutter();
        PanelNotice("已请求撤回让路并暂停 30 分钟，回看请打开控制台。");
    }

    static void PanelAction(int hit)
    {
        switch (hit)
        {
            case >= 0 and <= 3:
                SelectDrawerTab(hit);
                break;
            case HudBlade.Resume:
                if (!drawer.CanResume) break;
                ResetReadout();
                drawer.Hover = -1;
                panelDirty = true;
                break;
            case HudBlade.Probe:
                if (drawer.Held) ResetReadout();
                else if (drawer.IsInspecting) drawer.Held = true;
                panelDirty = true;
                break;
            case HudBlade.Minimum: case HudBlade.Maximum: case HudBlade.Peak:
                int point = ScopeLayout.JumpIndex(drawer, hit);
                if (hit == HudBlade.Peak && point >= 0 && drawer.Held && drawer.Cursor == point)
                    ResetReadout();
                else if (point >= 0)
                {
                    drawer.Cursor = point;
                    drawer.Held = true;
                }
                panelDirty = true;
                break;
            case HudBlade.Close: DismissDrawer(); break;
            case HudBlade.Feedback: Stutter(); break;
            case HudBlade.Protect:
                bool requested = actionTarget.TryProtect(out string notice);
                PanelNotice(notice, requested);
                break;
            case HudBlade.Pin: TogglePin(); break;
            case HudBlade.Studio: DismissDrawer(); OpenStudio(); break;
        }
    }

    [DllImport("user32.dll")] static extern nint SetCursor(nint cursor);

    static void Inspect(float x, float y)
    {
        if (drawer.Offline) return;
        int point = drawer.CanInspect ? ScopeLayout.Locate(drawer.Tab, x, y) : -1;
        // Hover never moves a held cursor. Require a deliberate horizontal
        // drag before displacing it, preserving click-to-resume and allowing
        // the pointer to cross from one track to the other.
        if (drawer.Held)
        {
            if (drawer.Pressed != HudBlade.Probe || point < 0) return;
            if (!scrubbing && MathF.Abs(x - probeDownX) < 3) return;
            scrubbing = true;
        }
        int core = ScopeLayout.CoreAt(drawer, x, y);
        if (drawer.Cursor == point && drawer.Core == core) return;
        drawer.Cursor = point;
        drawer.Core = core;
        panelDirty = true;
    }

    static nint PanelProc(nint h, uint msg, nuint w, nint l)
    {
        if (msg == 15 && panelPainter is BitmapPainter cpu) { cpu.PaintClient(); return 0; }
        if (msg == 0x84) return panelOpen && !Suppress() ? 1 : -1;
        if (msg == 0x10) { DismissDrawer(); return 0; }
        if (!panelOpen) return DefWindowProcW(h, msg, w, l);
        float scale = panelFrame.DpiScale;
        float x = (short)(l & 0xffff) / scale, y = (short)((l >> 16) & 0xffff) / scale;
        int Hit()
        {
            int plot = ScopeLayout.Hit(drawer, x, y);
            return plot >= 0 ? plot : HudBlade.Hit(x, y, drawer.CanProtect);
        }
        switch (msg)
        {
            case 0x20:
                if (drawer.Hover < 0 || App.Offscreen || drawer.Hover == HudBlade.Protect && !drawer.CanProtect) break;
                SetCursor(LoadCursorW(0, drawer.Hover == HudBlade.Probe ? 32515 : 32649));
                return 1;
            case 0x200:
                if (!trackingPanel) trackingPanel = Track(h, false);
                overPanel = true; hideAt = Never;
                // Disabled targets can explain why they are unavailable.
                // They remain excluded from Hit(), capture and submission.
                int hovered = HudBlade.Areas[HudBlade.Protect].Inside(x, y) ? HudBlade.Protect : Hit();
                if (hovered != HudBlade.Protect && drawer.Pressed != HudBlade.Protect && protectNeedsReentry)
                {
                    protectNeedsReentry = false;
                    panelDirty = true;
                }
                if (hovered != drawer.Hover)
                {
                    drawer.Hover = hovered; panelDirty = true;
                    if (!App.Offscreen) SetCursor(LoadCursorW(0, hovered == HudBlade.Probe ? 32515 : Hit() >= 0 ? 32649 : 32512));
                }
                Inspect(x, y);
                return 0;
            case 0x2A3:
                trackingPanel = overPanel = false; drawer.Hover = -1;
                protectNeedsReentry = false;
                panelWheel = probeWheel = 0;
                Inspect(-1, -1);
                if (drawer.Pressed >= 0)
                {
                    drawer.Pressed = -1; captureUntil = Never;
                    if (GetCapture() == h) ReleaseCapture();
                }
                panelDirty = true; ScheduleHide();
                return 0;
            case 0x201:
                if (!InputReady() || !panelShown) return 0;
                drawer.Pressed = Hit();
                if (drawer.Pressed >= 0)
                {
                    if (drawer.Pressed == HudBlade.Probe)
                    {
                        probeDownX = x; scrubbing = false;
                        Inspect(x, y);
                    }
                    captureUntil = Environment.TickCount64 + 12000;
                    actionTarget = renderedTarget;
                    SetCapture(h);
                    if (GetCapture() != h) { drawer.Pressed = -1; captureUntil = Never; }
                    panelDirty = true;
                }
                return 0;
            case 0x202:
                int down = drawer.Pressed, up = Hit();
                if (down == HudBlade.Probe && up == down) Inspect(x, y);
                bool moved = down == HudBlade.Probe && scrubbing;
                drawer.Pressed = -1; captureUntil = Never;
                if (GetCapture() == h) ReleaseCapture();
                if (down == HudBlade.Protect && protectNeedsReentry && HudBlade.Areas[HudBlade.Protect].Inside(x, y))
                    PanelNotice(stale ? "采样中断，收到新读数后再试。" : "调度目标已变化，请核对后再点。");
                if (HudGeometry.ReportableClick(down, up, moved, !InputReady())) PanelAction(up);
                panelDirty = true;
                return 0;
            case 0x1F: case 0x215:
                drawer.Pressed = -1; captureUntil = Never; panelDirty = true; break;
            case 0x20A:
                if (!overPanel || !InputReady() || drawer.Pressed >= 0) return 0;
                // WM_MOUSEWHEEL includes MK_CONTROL. No keyboard hook or
                // focus transfer is needed. Fractional wheel steps of these
                // two gestures must never combine to release a frozen view.
                if ((w & 8) != 0 && drawer.Held && drawer.IsInspecting)
                {
                    panelWheel = 0;
                    int next = Math.Clamp(drawer.Cursor - WheelSteps(ref probeWheel, w), 0, ScopeLayout.Points - 1);
                    if (next != drawer.Cursor) { drawer.Cursor = next; panelDirty = true; }
                    return 0;
                }
                probeWheel = 0;
                int steps = WheelSteps(ref panelWheel, w);
                if (steps != 0)
                {
                    SelectDrawerTab(Turn(drawer.Tab, steps, HudBlade.Tabs.Length));
                }
                return 0;
            case 0x02E0:
                panelDirty = true; return 0;
        }
        return DefWindowProcW(h, msg, w, l);
    }
}
