using System.Diagnostics;
using System.Runtime.InteropServices;
using static Pulse.Native;

namespace Pulse;

static unsafe partial class Shell
{
    static string Class => "Pulse.Monitor.4" + App.Channel;
    const uint Update = 0x8021, Alert = 0x8022, StudioMsg = 0x8023, PreviewMsg = 0x8024,
        FgMsg = 0x8025, ExitMsg = 0x8026, ThemesMsg = 0x8027;
    const uint WmQuit = 0x12, QsAllInput = 0x04FFu, MwmoInputAvailable = 0x0004u;
    const uint WsPopup = 0x80000000u;
    const uint LiteStyle = 0x08080088u; // layered, tool window, topmost, no activation
    static uint Style(bool useLite) => useLite ? LiteStyle : WindowStyle;
    const long Never = long.MaxValue;

    public static nint Handle;
    public static nint Pop => panel;
    public static long Draws, DrawTicks, LastDraw;
    static long commits, backpressure, capsuleDraws, panelDraws, peekDraws;
    static long lastDrawAt, retryAt = Never, releaseAt = Never;
    static long menuCursorQueries, provisionalUntil = Never, lastSeenTime;
    static nint provisionalMonitor;
    static int posted, failed, activeRegion = -1;
    static DeviceLostException deviceLoss;
    static bool hidden, shown, expanded, protectedScreen, activeMenu;
    static bool dirty = true, sampleReady, focusChanged;
    static float dpiScale = 1f;
    static HorizonState state = HorizonState.Whisper;
    static ForegroundHook fgHook;
    static GraphicsDeviceContext gpuDevice;
    static WidgetPainter renderer;
    static uint deviceGen;
    static bool lite, requestedLite;
    static volatile int materialFailures;
    const int MaterialFailureLimit = 3;
    const string MaterialWarning = "完整绘制失败，已临时切换为轻量绘制。可从托盘重试。";
    static bool TemporaryLite => materialFailures >= MaterialFailureLimit;
    static string TrayTip => TemporaryLite ? "Pulse · " + MaterialWarning :
        App.Testing ? "Pulse · 独立验证" : "Pulse · 双击打开控制台";

    static readonly List<Screen> screens = new();
    static readonly List<nint> monitorHandles = new();
    static readonly List<float> scales = new();
    static readonly BarFrame frame = new();
    static readonly ThemeStore themes = new();
    static Profile page;
    static Settings settings;
    static Sample data;
    static Rect rect;
    static nint appIcon, power;
    static Tray tray;
    static uint taskbar;
    static string showKey = "", expandKey = "", feedbackKey = "";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint ExtractIconExW(string path, int index, nint large, out nint small, int count);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(nint h, string text, string title, uint flags);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

    public static string Status()
    {
        bool fallback = TemporaryLite;
        return $"Visible={shown}\nLite={lite}\nRequestedLite={App.Config.Lite}\nGraphicsFallback={fallback}\nGraphicsWarning={(fallback ? MaterialWarning : "")}" +
            $"\nLocked={hidden || protectedScreen || App.Locked || App.Off}\nBounds={rect.L},{rect.T},{rect.W},{rect.H}" +
            $"\nShow={showKey}\nUnlock={expandKey}\nFeedbackHotkey={feedbackKey}\nHorizonState={state}\nPinned={App.Config.Horizon.Pinned}" +
            $"\nDpi={dpiScale:F2}\nSettled={!dirty && !dragging}\nBladeOpen={panelOpen}\nDeviceGen={deviceGen}" +
            $"\nOverlaySuppressed={protectedScreen}\nPeekVisible={peekShown}\nCapsuleDraws={capsuleDraws}\nPanelDraws={panelDraws}\nBitmapSurface={CpuBar}" +
            $"\nHudHeap={IdleHeap.Status}\nGpuResident={gpuDevice != null}\nPreparingGraphics={coldResume || pendingDevice != null}\nHandoffDraws={handoffDraws}\nPeekDraws={peekDraws}\nCommits={commits}\nDeferredFrames={backpressure}\nTrayCursorQueries={menuCursorQueries}\nDragSink={dragSink}\nInputMode=Win32Events";
    }

    public static int Dashboard()
    {
        if (Request(false, false)) return 0;
        string exe = Path.Combine(App.Root, "Pulse.exe");
        if (File.Exists(exe))
        {
            lock (ProcessGate.Sync)
                Process.Start(new ProcessStartInfo(exe, "--open") { UseShellExecute = false, WorkingDirectory = App.Root })?.Dispose();
            return 0;
        }
        MessageBoxW(0, "未找到 Pulse 监控栏。请重新启动 Pulse。", "Pulse", 0x30);
        return 34;
    }

    public static bool Request(bool exit, bool preview)
    {
        var hwnd = FindWindowW(Class, "Pulse");
        return hwnd != 0 && PostMessageW(hwnd, exit ? ExitMsg : preview ? PreviewMsg : StudioMsg, 0, 0);
    }

    public static void Notify()
    {
        nint h = Handle;
        if (h != 0 && Interlocked.Exchange(ref posted, 1) == 0 && !PostMessageW(h, Update, 0, 0))
            Volatile.Write(ref posted, 0);
    }

    public static void Close() { if (Handle != 0) PostMessageW(Handle, 16, 0, 0); }

    public static int MonitorCount { get { lock (screens) return screens.Count; } }
    public static int DesktopWidth(int index)
    {
        lock (screens) return index >= 0 && index < screens.Count
            ? Math.Max(100, (int)MathF.Floor((screens[index].Work.W - 8) / scales[index])) : 1920;
    }

    static int ScreenId
    {
        get
        {
            int index = dragging ? dragMonitor : awaitingDock ? dockMonitor : App.Config.Monitor;
            return (uint)index < screens.Count ? index : 0;
        }
    }
    static bool Suppress() => monitorHandles.Count > 0 && ProtectMonitor(monitorHandles[ScreenId]);
    static bool ProtectMonitor(nint monitor) => App.ShouldHideOverlay(monitor) ||
        (monitor != 0 && monitor == provisionalMonitor && App.Config.GamePassThrough && Environment.TickCount64 < provisionalUntil);

    static void ProtectNewFullscreen()
    {
        // Cover the interval before the first classified sample. Only a foreground
        // borderless window covering this exact monitor can claim it temporarily.
        provisionalMonitor = 0; provisionalUntil = Never;
        if (!App.Config.GamePassThrough || !App.Bus.Plane3Foreground.TryRead(out var fg) ||
            fg.IsOwnWindow != 0 || fg.Hwnd == 0 || fg.Pid <= 0 || fg.Pid == Environment.ProcessId ||
            fg.Hwnd != GetForegroundWindow() || fg.Hwnd == GetShellWindow() || fg.Hwnd == GetDesktopWindow() ||
            GetWindowThreadProcessId(fg.Hwnd, out int pid) == 0 || pid != fg.Pid ||
            !GetWindowRect(fg.Hwnd, out var r) || (GetWindowLongPtrW(fg.Hwnd, -16) & 0x00C00000) != 0 ||
            (GetWindowLongPtrW(fg.Hwnd, -20) & 0x80) != 0) return;
        nint monitor = MonitorFromWindow(fg.Hwnd, 0);
        int index = monitorHandles.IndexOf(monitor);
        if (monitor == 0 || index < 0) return;
        Rect b = screens[index].Bounds;
        if (r.L <= b.L && r.T <= b.T && r.R >= b.R && r.B >= b.B)
        {
            provisionalMonitor = monitor;
            provisionalUntil = Environment.TickCount64 + 1800;
        }
    }

    [UnmanagedCallersOnly]
    static int ScreenCb(nint mon, nint dc, nint bounds, nint param)
    {
        try
        {
            Screen s = new() { cb = (uint)sizeof(Screen) };
            if (GetMonitorInfoW(mon, ref s))
            {
                int at = (s.flags & 1) != 0 ? 0 : screens.Count;
                float scale = 1;
                try
                {
                    if (GetDpiForMonitor(mon, 0, out uint dpi, out _) >= 0 && dpi is >= 48 and <= 480)
                        scale = dpi / 96f;
                }
                catch (EntryPointNotFoundException) { }
                screens.Insert(at, s);
                monitorHandles.Insert(at, mon);
                scales.Insert(at, scale);
            }
        }
        catch { }
        return 1;
    }

    static void Monitors()
    {
        lock (screens)
        {
            screens.Clear(); scales.Clear(); monitorHandles.Clear();
            EnumDisplayMonitors(0, 0, (nint)(delegate* unmanaged<nint, nint, nint, nint, int>)&ScreenCb, 0);
            if (screens.Count == 0)
            {
                screens.Add(Monitor(0));
                monitorHandles.Add(MonitorFromWindow(0, 1));
                scales.Add(1);
            }
        }
    }

    static string Hotkey(int id, uint code, string name)
    {
        if (App.Testing) return "测试";
        return RegisterHotKey(Handle, id, 0x4003, code) ? "Ctrl+Alt+" + name :
            RegisterHotKey(Handle, id, 0x4007, code) ? "Ctrl+Alt+Shift+" + name : "已占用";
    }

    public static void Init(bool ownsForeground = true)
    {
        Monitors();
        nint instance = GetModuleHandleW(0);
        ExtractIconExW(Environment.ProcessPath, 0, 0, out appIcon, 1);
        fixed (char* name = Class)
        {
            var cls = new WndClass
            {
                proc = (nint)(delegate* unmanaged<nint, uint, nuint, nint, nint>)&Proc,
                instance = instance, icon = appIcon, name = (nint)name, cursor = LoadCursorW(0, 32512)
            };
            if (RegisterClassW(ref cls) == 0) throw new System.ComponentModel.Win32Exception();
        }
        lite = requestedLite = App.Config.Lite;
        Handle = CreateWindowExW(Style(lite), Class, "Pulse", WsPopup, -30000, -30000,
            HudGeometry.PillWidth, HudGeometry.PillHeight, 0, 0, instance, 0);
        if (Handle == 0) throw new System.ComponentModel.Win32Exception();

        if (!App.Offscreen)
        {
            ConfigurePeek();
            if (ownsForeground)
            {
                fgHook = new ForegroundHook(App.Bus, ForegroundChanged);
                fgHook.Start();
            }
        }
        taskbar = RegisterWindowMessageW("TaskbarCreated");
        WTSRegisterSessionNotification(Handle, 0);
        Guid g = new("6fe69556-704a-47a0-8f24-c28d936fda47");
        power = RegisterPowerSettingNotification(Handle, ref g, 0);
        showKey = Hotkey(1, 121, "F10");
        expandKey = Hotkey(2, 120, "F9");
        feedbackKey = Hotkey(3, 0x42, "B");
        tray = new() { size = (uint)sizeof(Tray), hwnd = Handle, id = 1, flags = 7, msg = Alert,
            icon = appIcon != 0 ? appIcon : LoadIconW(0, 32516) };
        fixed (char* p = tray.tip) Copy(p, 128, TrayTip);
        if (!App.Offscreen) Shell_NotifyIconW(0, ref tray);
        ReloadThemes();
    }

    static void ReloadThemes() => ThreadPool.QueueUserWorkItem(static _ =>
    {
        ThemeStore.RefreshManifests();
        nint h = Handle;
        if (h != 0 && !App.Ending) PostMessageW(h, ThemesMsg, 0, 0);
    });

    internal static bool ReconcileForeground() => fgHook?.Reconcile(true) ?? false;
    internal static int ForegroundRepairs => fgHook?.Repairs ?? 0;
    internal static void ForegroundChanged(ForegroundPlane plane)
    {
        // The daemon has already published its current foreground plane. Do
        // not suspend valid desktop clicks until the next one-second sample.
        if (fgHook != null) App.Wake();
        nint h = Handle;
        if (h != 0)
            PostMessageW(h, FgMsg, plane.IsOwnWindow == 0 && plane.Pid != Environment.ProcessId ? 1u : 0u, 0);
    }

    static void Copy(char* p, int n, string text)
    {
        int len = Math.Min(text.Length, n - 1);
        text.AsSpan(0, len).CopyTo(new Span<char>(p, len));
        p[len] = default;
    }

    static long NextDeadline()
    {
        long due = Math.Min(retryAt, Math.Min(releaseAt, Math.Min(hideAt, panelReleaseAt)));
        due = Math.Min(due, Math.Min(peekUntil, noticeUntil));
        due = Math.Min(due, Math.Min(provisionalUntil, captureUntil));
        due = Math.Min(due, Math.Min(dockUntil, handoffUntil));
        due = Math.Min(due, Math.Min(wakeUntil, coverUntil));
        if (!activeMenu && !hidden && !protectedScreen && !App.Locked && !App.Off && !peekActive && !pressPending && !dragging && retryAt == Never)
        {
            if (!overBar) due = Math.Min(due, discardAt);
            if (!panelOpen) due = Math.Min(due, promoteAt);
            if (!overBar && !panelOpen) due = Math.Min(due, restoreAt);
            if (renderer is Renderer { LastPresentBusy: true } r) due = Math.Min(due, r.RetryDue);
            else if (panelOpen && panelPainter is Renderer dr) due = Math.Min(due, dr.RetryDue);
            if (shown && data != null && !stale) due = Math.Min(due, lastSampleAt + SampleTimeoutMs);
        }
        return due;
    }

    internal static long ReportedSample;
    internal static volatile string StudioOverlay = "hidden";
    public static void Loop()
    {
        nint* handles = stackalloc nint[2];
        Renderer ready = null;
        while (!App.Ending)
        {
            try
            {
                var incoming = App.Latest;
                Step(ready);
                // A protected monitor may be on the other side of the desktop.
                // Tell Studio what happened to this HUD, not a global inference.
                StudioOverlay = peekShown ? "peek" : shown ? "visible" :
                    protectedScreen && !hidden ? "avoiding" : "hidden";
                // The reader posts a notification before the UI thread has
                // processed visibility. Acknowledge only after that step.
                if (incoming.Time != 0 && incoming.Time != ReportedSample && ReferenceEquals(incoming, App.Latest))
                {
                    Volatile.Write(ref ReportedSample, incoming.Time);
                    App.Wake();
                }
            }
            catch (Exception ex) { RenderFailure(ex); }
            ready = null;
            if (App.Ending) break;
            long deadline = NextDeadline();
            uint timeout = deadline == Never ? uint.MaxValue :
                (uint)Math.Clamp(deadline - Environment.TickCount64, 0L, int.MaxValue);
            int count = 0;
            Renderer bar = renderer as Renderer, drawer = panelPainter as Renderer;
            if (!pressPending && !dragging && retryAt == Never)
            {
                if (bar != null && bar.PendingWaitable != 0) handles[count++] = bar.PendingWaitable;
                else if (bar is not { LastPresentBusy: true } && panelOpen && drawer != null && drawer.PendingWaitable != 0)
                    handles[count++] = drawer.PendingWaitable;
            }
            uint result = MsgWaitForMultipleObjectsEx((uint)count, handles, timeout, QsAllInput, MwmoInputAvailable);
            if (result < count)
            {
                ready = handles[result] == bar?.PendingWaitable ? bar : drawer;
                ready?.Grant();
            }
            else if (result == uint.MaxValue)
            {
                // Broken driver handle. Drop it instead of spinning the UI thread.
                RenderFailure(new System.ComponentModel.Win32Exception());
                continue;
            }
            // Keep input responsive when movement events arrive continuously.
            for (int i = 0; i < 64 && PeekMessageW(out var msg, 0, 0, 0, 1); i++)
            {
                if (msg.msg == WmQuit) { App.Ending = true; break; }
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
    }

    public static void Dispose()
    {
        if (Handle == 0) return;
        for (int id = 1; id <= 3; id++) UnregisterHotKey(Handle, id);
        WTSUnRegisterSessionNotification(Handle);
        if (power != 0) UnregisterPowerSettingNotification(power);
        if (!App.Offscreen) Shell_NotifyIconW(2, ref tray);
        fgHook?.Dispose(); fgHook = null;
        CancelRestore();
        DragSink(false);
        UnregisterPeek();
        DropGraphics();
        var h = Handle; Handle = 0; DestroyWindow(h);
        if (appIcon != 0) { DestroyIcon(appIcon); appIcon = 0; }
    }

    public static void Layout(BarFrame f, Profile profile, Sample s, TelemetryBlackboard board, int width, int hovered = -1)
    {
        int count = profile.Slots.Length, total = 0;
        foreach (var slot in profile.Slots) total += slot.Width;
        f.Width = HudGeometry.Width(total, count, width);
        f.Height = HudGeometry.BarHeight;
        f.Theme = profile.Theme; f.Opacity = profile.Opacity; f.Cut = profile.Cut; f.Refraction = profile.Refraction;
        f.Severity = Math.Max(s.Severity, s.BrainAlert); f.Remote = s.Remote; f.Count = count;
        if (f.Slots.Length != count)
        {
            f.Slots = new BarSlot[count];
            for (int i = 0; i < count; i++) f.Slots[i] = new();
        }
        // Reserve the minimum readable width before distributing extra space.
        int floor = Math.Min(68, f.Width / count);
        int extra = f.Width - floor * count;
        int budget = Math.Max(1, total - 68 * count);
        int x = 0, weight = 0;
        for (int i = 0; i < count; i++)
        {
            var item = profile.Slots[i]; var b = f.Slots[i];
            b.X = x;
            weight += item.Width - 68;
            x = i == count - 1 ? f.Width : (i + 1) * floor + weight * extra / budget;
            b.Width = x - b.X; b.Hover = i == hovered;
            Catalog.Fill(b, item, s, board);
            if (b.Unit == "fps") b.Unit = "FPS";
            // A quantity can be known even if its capacity isn't. The
            // catalog's nominal 12 GiB would imply a false fill level.
            if (item.Id == "vram" && !(s.VramTotal > 0 && double.IsFinite(s.VramTotal)))
            {
                b.Percent = float.NaN;
                b.Count = 0;
                b.Sub = "";
            }
            b.Selected = false;
            b.IsGuard = item.Id == "guard";
            b.Channel = item.Id switch
            {
                "gpu" or "gpuTemp" or "gpuPower" or "gpuMHz" or "vram" or "vramTemp" or "nvDec" or "nvEnc" or
                "commit" or "up" or "tunUp" or "proxyPing" or "p99" or "mediaP99" or "eCore" => 2,
                _ => 1
            };
            switch (item.Id)
            {
                case "disk1Ops" or "disk2Ops" when b.Width < 64: b.Label = item.Id == "disk1Ops" ? "盘1 IOPS" : "盘2 IOPS"; break;
                case "battery" when b.Width < 64: b.Label = "电量"; break;
                case "fps" when b.Width < 64: b.Label = "前台提交"; break;
                case "guard":
                    // Keep the balance visible when the user expands the
                    // capsule or peeks at a protected screen. Change only
                    // this frame, never the configured style or click target.
                    var memory = MemoryNotice.Read(s);
                    if (memory.Active)
                    {
                        b.Label = memory.Label; b.Value = memory.Digits; b.Unit = memory.Unit;
                        b.Style = "badge"; b.Sub = ""; b.Count = 0; b.Percent = float.NaN;
                        break;
                    }
                    if (b.Severity > 0) break;
                    b.Value = s.PendingCount > 0 ? "恢复待查" : s.Paused ? "让路暂停" :
                        s.Authority == "Blocked" ? "只读保护" :
                        s.Authority != "Active" ? (s.BrainStatus == "模拟观察" ? "仅模拟" : "只读") :
                        s.GovernorActive ? "后台限速" : s.PackingCount > 0 ? "正在让路" :
                        s.ShieldedCount > 0 ? "内存保护" : s.Leases > 0 ? "已调整" :
                        s.BrainStatus == "温控只读" ? "温控只读" :
                        s.ThermalGrade >= 2 ? s.BrainStatus : "未调整";
                    break;
                case "cpu" when !double.IsFinite(s.CpuTemp) || b.Width < 72: b.Label = "CPU"; break;
                case "gpu" when !double.IsFinite(s.GpuTemp) || b.Width < 72: b.Label = "GPU"; break;
                case "vram" when !double.IsFinite(s.VramTemp) || b.Width < 72: b.Label = "显存"; break;
                case "fps" when string.IsNullOrWhiteSpace(b.Label): b.Label = "前台提交"; break;
                case "clock" when b.Width < 78: b.Value = b.Value.Length >= 5 ? b.Value[..5] : b.Value; break;
                case "mediaFps" or "mediaP99" when s.MediaPresenterPid <= 0:
                    b.Value = "—"; b.Sub = ""; b.Count = 0; b.Percent = float.NaN; break;
            }
        }
    }

    internal static int NextMaterialFailures(int previous, bool fullFailure, bool reset = false)
        => reset ? 0 : previous >= MaterialFailureLimit ? MaterialFailureLimit :
            fullFailure ? Math.Max(0, previous) + 1 : 0;

    static void UpdateMaterialState(bool fullFailure, bool reset = false)
    {
        bool before = TemporaryLite;
        materialFailures = NextMaterialFailures(materialFailures, fullFailure, reset);
        if (before == TemporaryLite) return;
        fixed (char* tip = tray.tip) Copy(tip, 128, TrayTip);
        if (!App.Offscreen)
        {
            tray.flags = 4;
            Shell_NotifyIconW(1, ref tray);
            tray.flags = 7;
        }
    }

    static void RetryGraphics()
    {
        bitmapUnavailable = false;
        gpuRetryAfter = 0;
        promoteAt = Never;
        UpdateMaterialState(false, true);
        failed = 0; retryAt = Never; dirty = true;
    }

    static WidgetPainter NewPainter(nint hwnd)
    {
        if (lite) return new LiteRenderer(hwnd);
        if (gpuDevice == null)
        {
            gpuDevice = new GraphicsDeviceContext(true);
            deviceGen = gpuDevice.Generation;
        }
        return new Renderer(hwnd, gpuDevice);
    }

    static void DropGraphics(bool idle = false)
    {
        if (idle) coldResume = !requestedLite && !TemporaryLite;
        else EndPeek();
        DestroyPanel();
        // Retain only the tiny software surface on a long hide. Its private
        // bitmap can be revealed immediately without recreating WIC/DWrite.
        if (renderer != bitmapBar) renderer?.Dispose();
        renderer = null;
        cachedGpu?.Dispose(); cachedGpu = null;
        discardAt = Never;
        if (!idle || bitmapBar is { Compact: false }) DestroyBitmap();
        ReleaseDevice();
        releaseAt = Never;
    }

    static void RenderFailure(Exception ex)
    {
        if (CpuBar)
        {
            bitmapUnavailable = true;
            CancelRestore();
            App.Error("静态界面", ex);
            Retreat();
            DropGraphics();
            retryAt = Environment.TickCount64 + 16;
            return;
        }
        CancelRestore();
        App.Error("界面绘制", ex);
        UpdateMaterialState(!lite);
        Retreat();
        DropGraphics();
        retryAt = Environment.TickCount64 + (TemporaryLite && !lite ? 10 : Math.Min(10000, 500 * ++failed));
        dirty = false;
    }

    static void SwitchRenderer(bool targetLite)
    {
        if (lite == targetLite) return;
        Retreat();
        DropGraphics();
        lite = targetLite;
        SetWindowLongPtrW(Handle, -20, (nint)Style(lite));
        SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x37);
        activeRegion = -1;
        dirty = true;
    }

    static void Retreat()
    {
        middleSlot = -1;
        PauseRestore();
        EndCover();
        promoteAt = Never;
        if (pressPending || dragging) EndDrag(false);
        HidePop();
        if (shown) { ShowWindow(BarWindow, 0); shown = false; visibleWindow = 0; }
        if (renderer is Renderer r) r.CancelDeferred();
        expanded = overBar = trackingBar = false;
        hover = -1; hideAt = Never;
        state = HorizonState.Whisper;
        if (releaseAt == Never && (renderer != null || gpuDevice != null)) releaseAt = Environment.TickCount64 + 15000;
    }

    const int SampleTimeoutMs = 10000;
    static long lastSampleAt, targetGeneration;
    static string observedTargetId = "";
    static bool stale;

    // The native popup owns a nested message loop. Remember deliveries there
    // too: a long-open menu can have fresh samples, a new worker or a gap.
    static void ObserveSample(Sample s, long now)
    {
        bool changed = s.Time != lastSeenTime;
        if (observedTargetId != s.LearningTargetId ||
            changed && (s.Time < lastSeenTime || now - lastSampleAt >= SampleTimeoutMs))
            targetGeneration++;
        observedTargetId = s.LearningTargetId;
        if (!changed) return;
        lastSampleAt = now;
        lastSeenTime = s.Time;
    }

    // Check the deadline again at release. The down/up messages can both
    // arrive before the idle pass that normally marks a sample as stale.
    static bool FreshForAction(Sample s) => !App.Off && !App.Locked && !s.Locked && !stale &&
        s.Time > 0 && lastSeenTime > 0 && Environment.TickCount64 - lastSampleAt < SampleTimeoutMs;
    static int ValueBucket(double value) => double.IsFinite(value) ? (int)Math.Clamp(Math.Round(value), 0, 100) : -1;

    static void Step(Renderer ready)
    {
        long now = Environment.TickCount64;
        if (deviceLoss != null)
        {
            var loss = deviceLoss;
            deviceLoss = null;
            RenderFailure(loss);
        }
        if (awaitingDock && (now >= dockUntil || dockRevision != App.Config.Revision || dockMonitor >= screens.Count))
        {
            awaitingDock = false;
            dockUntil = Never;
            dirty = true;
        }
        if (now >= captureUntil)
        {
            // One-shot cancellation if a background HWND loses the release.
            EndDrag(false);
            drawer.Pressed = -1;
            if (panel != 0 && GetCapture() == panel) ReleaseCapture();
            captureUntil = Never;
            ScheduleHide();
        }
        if (now >= provisionalUntil) { provisionalMonitor = 0; provisionalUntil = Never; }
        if (now >= retryAt) { retryAt = Never; dirty = true; }
        if (now >= panelReleaseAt) DestroyPanel();
        if (now >= releaseAt) DropGraphics(idle: true);
        if (now >= coverUntil) EndCover();
        if (now >= handoffUntil) EndHandoff();
        if (now >= noticeUntil) { drawer.Notice = ""; noticeUntil = Never; panelDirty = true; }
        if (now >= peekUntil) FinishPeek();
        if (now >= hideAt)
        {
            hideAt = Never;
            if (!overBar && !overPanel && !pressPending && !dragging && !activeMenu)
            {
                HidePop();
                if (HudGeometry.Collapse(App.Config.Horizon.Pinned, App.Config.Dodge, false, overBar, overPanel))
                { expanded = false; hover = -1; dirty = true; }
            }
        }

        var c = App.Config;
        var s = App.Latest;
        if (c != settings)
        {
            ConfigurePeek();
            if (c.Lite != requestedLite) { requestedLite = c.Lite; RetryGraphics(); }
            if (settings != null && (settings.Monitor != c.Monitor || settings.Dock != c.Dock ||
                settings.Page != c.Page || settings.Auto != c.Auto)) HidePop();
            if (settings != null && settings.Horizon.Pinned != c.Horizon.Pinned)
            {
                foldedPin = false;
                expanded = panelOpen;
                if (panelOpen) panelDirty = true;
            }
            settings = c; dirty = true;
        }
        if (focusChanged)
        {
            middleSlot = -1;
            focusChanged = false;
            ProtectNewFullscreen();
            if (panelOpen && !activeMenu) { HidePop(); ScheduleHide(); }
        }
        // Age samples even while hidden. Revealing a protected or idle bar
        // must not make the last pre-hide reading fresh again.
        ObserveSample(s, now);
        bool nextStale = s.Time != 0 && now - lastSampleAt >= SampleTimeoutMs;
        if (nextStale != stale) { stale = nextStale; dirty = panelDirty = true; }
        bool suppressed = WaitingForActivity(s, now) || Suppress();
        if (suppressed != protectedScreen) { protectedScreen = suppressed; dirty = true; }
        if (hidden || App.Locked || App.Off)
        {
            FinishPeek(); Retreat(); sampleReady = dirty = false; return;
        }
        if (protectedScreen && !peekActive)
        {
            // The first visible frame may itself follow a protected launch.
            if (renderer == null && !requestedLite && !TemporaryLite) coldResume = true;
            Retreat(); sampleReady = dirty = false; return;
        }
        if (s.Time == 0 || retryAt != Never) return;
        if (activeMenu || pressPending || dragging) return;
        if (peekActive)
        {
            if (!peekShown || sampleReady || dirty) DrawPeek(c, s);
            dirty = sampleReady = false;
            return;
        }

        releaseAt = Never;
        var p = c.Profiles[c.Choose(s)];
        bool allowBitmap = CanUseBitmap(c, p);
        bool compact = !FullBar(c) && allowBitmap;
        if (compact && coldResume) CancelRestore();
        if (requestedLite || TemporaryLite)
        {
            if (coldResume) CancelRestore();
            SwitchRenderer(true);
        }
        else if (coldResume) ResumeGraphics(now);
        else SwitchRenderer(false);
        if (!lite && !coldResume) SelectRenderer(compact, allowBitmap, now);
        bool full = FullBar(c);
        bool wasFull = state is HorizonState.Clarity or HorizonState.Blade;
        if (full != wasFull) { dirty = true; hover = -1; }
        if (page != p)
        {
            if (page != null && panelOpen)
            {
                if (panelSlot >= p.Slots.Length || p.Slots[panelSlot].Id != panelMetric) HidePop();
                else panelDirty = true;
            }
            page = p; dirty = true;
        }
        if (sampleReady)
        {
            sampleReady = false;
            if (!dirty && shown && full && s != data) dirty = true;
            // Changes of alarm or resource take precedence over the ordinary redraw cadence.
            if (!dirty && shown && !full && !UnchangedWhisper(data, s, out bool immediate, p) &&
                (immediate || now - lastDrawAt >= 1800)) dirty = true;
            if (panelOpen && s != data && (!drawer.Held || HudTarget.Read(s) != renderedTarget ||
                Math.Max(s.Severity, s.BrainAlert) != drawer.AlertLevel)) panelDirty = true;
            if (!stale) AlertUser(s);
        }
        if (dirty || renderer == null)
        {
            dirty = false;
            DrawBar(c, s, p, full, !wasFull && full);
            data = s;
            if (retryAt != Never) return;
            state = full ? panelOpen ? HorizonState.Blade : HorizonState.Clarity : HorizonState.Capsule;
        }
        else if (renderer is Renderer main && main.LastPresentBusy && (main == ready || now >= main.RetryDue))
            Paint(main, frame, true);
        if (renderer is Renderer { LastPresentBusy: true }) return;
        RevealBar();
        state = full ? panelOpen ? HorizonState.Blade : HorizonState.Clarity : HorizonState.Capsule;
        if (panelOpen) PaintPanel(c, s, ready);
        if (!lite && materialFailures != 0) UpdateMaterialState(false);
        failed = 0;
    }

    static string Percent(double v) => double.IsFinite(v) ? ValueBucket(v).ToString() + "%" : "—";

    static bool FillLayout(BarFrame f, Profile p, Sample s, int width, int hovered)
    {
        // Do not stall the message pump behind history serialization in Studio.
        if (!System.Threading.Monitor.TryEnter(App.Gate)) return false;
        try { Layout(f, p, s, App.Board, width, hovered); }
        finally { System.Threading.Monitor.Exit(App.Gate); }
        if (stale)
        {
            f.Severity = 2;
            for (int i = 0; i < f.Count; i++)
            {
                var item = f.Slots[i];
                item.Label = i == 0 ? "Pulse" : Catalog.All[Catalog.Map[p.Slots[i].Id]].Name;
                item.Value = i == 0 ? "采样中断" : "—";
                item.CompactLabel = item.Sub = item.Unit = "";
                item.Severity = i == 0 ? 2 : 0;
                item.Style = "label"; item.Count = 0; item.Percent = float.NaN;
            }
        }
        return true;
    }

    static void DrawBar(Settings c, Sample s, Profile p, bool full, bool enter)
    {
        int mi = ScreenId;
        dpiScale = scales[mi];
        int max = DesktopWidth(mi);
        if (full)
        {
            if (!FillLayout(frame, p, s, max, hover))
            {
                retryAt = Environment.TickCount64 + 16; return;
            }
            if (panelOpen && (uint)panelSlot < (uint)frame.Count) frame.Slots[panelSlot].Selected = true;
        }
        else
        {
            frame.Width = Math.Min(HudGeometry.PillWidth, max); frame.Height = HudGeometry.PillHeight;
            frame.Theme = p.Theme; frame.Opacity = p.Opacity; frame.Refraction = p.Refraction;
            FillWhisper(frame, s, stale, p);
            frame.CapsuleHover = overBar;
            frame.Count = 0;
        }
        frame.HorizonMode = full ? 2 : 1;
        frame.Remote = s.Remote;
        frame.BottomAnchored = CurrentDock(c) is "bottom" or "taskbar";
        frame.ReduceMotion = c.ReduceMotion || s.Remote;
        SizeFrame(frame, dpiScale);
        var next = Placement(c, screens[mi], frame.Width, frame.Height, dpiScale);
        // Fully prepare a redirected bitmap before exposing a larger client
        // area. WM_PAINT can run synchronously during SetWindowPos.
        if (CpuBar) Paint(renderer, frame, false);
        bool resized = rect.W != next.W || rect.H != next.H;
        if (rect.L != next.L || rect.T != next.T || resized || !shown || visibleWindow != Destination)
        {
            EndCover();
            rect = next;
            SetWindowPos(Destination, -1, next.L, next.T, next.W, next.H, 0x10);
        }
        int radius = HudGeometry.Px(full ? p.Cut < 0 ? themes.Get(p.Theme).Cut : p.Cut : HudGeometry.FoldRadius, dpiScale);
        if (resized || radius != activeRegion)
        {
            HudRegion.Apply(Destination, rect.W, rect.H, radius);
            activeRegion = radius;
        }
        if (CpuBar) return;
        renderer ??= NewPainter(Handle);
        if (enter && !frame.ReduceMotion && renderer is Renderer r) r.Enter(frame.BottomAnchored);
        Paint(renderer, frame, false);
    }

    static void SizeFrame(BarFrame f, float scale)
    {
        int width = f.Width;
        f.DpiScale = scale;
        f.Width = Math.Max(1, HudGeometry.Px(width, scale));
        f.Height = Math.Max(1, HudGeometry.Px(f.Height, scale));
        if (f.Width == width || f.Count <= 0) return;
        for (int i = 0; i < f.Count; i++)
        {
            var b = f.Slots[i];
            int next = (b.X + b.Width) * f.Width / width;
            b.X = b.X * f.Width / width;
            b.Width = next - b.X;
        }
    }

    static Rect Placement(Settings c, Screen screen, int w, int h, float scale)
    {
        if (App.Offscreen) return new(-30000, -30000, w, h);
        var area = screen.Work;
        string dock = CurrentDock(c);
        int x = area.L + HudGeometry.Anchor(area.W, w, awaitingDock ? dockOffset : c.DockOffset, scale);
        int y = dock is "bottom" or "taskbar" ? area.B - h : area.T;
        if (dock == "float")
        {
            x = Math.Clamp(awaitingDock ? dockX : c.X, area.L, Math.Max(area.L, area.R - w));
            y = Math.Clamp(awaitingDock ? dockY : c.Y, area.T, Math.Max(area.T, area.B - h));
        }
        return new(x, y, w, h);
    }

    static void Paint(WidgetPainter target, BarFrame f, bool retry)
    {
        long before = target.Presents, commit = target.Commits, busy = target.Backpressure;
        long start = Stopwatch.GetTimestamp();
        if (retry && target is Renderer r) r.RetryPresent();
        else target.Draw(f);
        LastDraw = Stopwatch.GetTimestamp() - start;
        DrawTicks += LastDraw;
        long count = target.Presents - before;
        Draws += count;
        commits += target.Commits - commit;
        backpressure += target.Backpressure - busy;
        if (target == renderer)
        {
            if (f.HorizonMode == 1) capsuleDraws += count;
            if (count > 0) lastDrawAt = Environment.TickCount64;
        }
        else if (target == panelPainter) panelDraws += count;
        else peekDraws += count;
    }
}
