using System.Diagnostics;
using static Pulse.Native;

namespace Pulse;

static unsafe partial class Shell
{
    const uint StudioNoticeMsg = 0x8028;
    static int notified, previewBusy, updateBusy;
    static long lastAlert;

    public static void StudioNotice()
    {
        if (Handle != 0) PostMessageW(Handle, StudioNoticeMsg, 0, 0);
    }

    static void Balloon(string title, string text, uint kind)
    {
        if (App.Testing || App.Offscreen || App.Locked || App.Off) return;
        fixed (char* t = tray.title) Copy(t, 64, title);
        fixed (char* b = tray.info) Copy(b, 256, text ?? "");
        tray.flags = 16; tray.infoFlags = kind;
        Shell_NotifyIconW(1, ref tray); tray.flags = 7;
    }

    static void AlertUser(Sample s)
    {
        int level = Math.Max(s.Severity, s.BrainAlert);
        if (level < 2 || protectedScreen || App.Testing || s.VideoActive || s.GameForeground ||
            level <= notified && Environment.TickCount64 < lastAlert + 600000) return;
        lastAlert = Environment.TickCount64; notified = level;
        Balloon(level >= 3 ? "Pulse · 严重预警" : "Pulse · 性能预警",
            s.Severity >= 2 ? s.Detail : s.BrainDetail, level >= 3 ? 3u : 2u);
    }

    static void OpenStudio() => Studio.Open();

    static void QueuePreview()
    {
        if (Interlocked.CompareExchange(ref previewBusy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(static _ =>
        {
            try { Checks.Preview(); }
            catch (Exception ex) { App.Error("导出预览", ex); }
            finally { Volatile.Write(ref previewBusy, 0); }
        });
    }

    static void CheckUpdates()
    {
        if (Interlocked.CompareExchange(ref updateBusy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(static _ =>
        {
            try { UpdateService.Check(); }
            catch (Exception ex) { App.Error("检查更新", ex); }
            finally { Volatile.Write(ref updateBusy, 0); }
        });
        Studio.OpenUpdates();
    }

    static void OpenLocation(bool guide)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var location = App.Data;
                if (guide)
                {
                    location = Path.Combine(App.Root, "README.md");
                    if (!File.Exists(location)) location = Path.Combine(App.Root, "使用说明.md");
                    if (!File.Exists(location)) location = Path.GetFullPath(Path.Combine(App.Root, "..", "README.md"));
                    if (!File.Exists(location)) { OpenStudio(); return; }
                }
                var start = guide
                    ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + location + "\"") { UseShellExecute = false }
                    : new ProcessStartInfo(location) { UseShellExecute = true };
                lock (ProcessGate.Sync) Process.Start(start)?.Dispose();
            }
            catch (Exception ex) { App.Error("打开本地文件", ex); }
        });
    }

    static void Popup()
    {
        if (activeMenu || App.Offscreen) return;
        activeMenu = true;
        fgHook?.NotifyOwnWindowActive(true);
        HidePop();
        var m = CreatePopupMenu();
        try
        {
            var c = App.Config; var s = App.Latest; int current = c.Choose(s);
            var menu = m;
            void Sub(string title)
            {
                var child = CreatePopupMenu();
                if (child == 0 || !AppendMenuW(m, 0x10, (nuint)child, title))
                {
                    if (child != 0) DestroyMenu(child);
                    throw new InvalidOperationException("无法创建托盘子菜单");
                }
                menu = child;
            }
            void Item(int id, string name, bool check = false) =>
                AppendMenuW(menu, id == 0 ? 0x800u : check ? 8u : 0u, (nuint)id, name.Replace("&", "&&"));
            void Info(string text) => AppendMenuW(menu, 3, 0, text.Replace("&", "&&"));

            Info("Pulse 4   ·   " + s.SceneName + "   ·   " + (protectedScreen ? "同屏隐藏中" : s.LearningStage));
            if (s.Severity > 0 && !string.IsNullOrWhiteSpace(s.Warning)) Info(s.Warning);
            if (TemporaryLite && !c.Lite) { Info(MaterialWarning); Item(33, "重试完整绘制"); }
            Item(0, "");
            Item(1, "打开控制台");
            Item(51, protectedScreen ? "在控制台查看详情" : "查看调度详情");
            Item(52, "刚才卡了，回退并反馈\t" + feedbackKey);
            HudTarget target = HudTarget.Read(s);
            if (target.Available) Item(53, "豁免最近目标 · " + target.Name);
            Item(8, s.Paused ? "恢复自动让路" : "撤销让路并暂停 30 分钟");
            Item(0, "");
            Item(2, (hidden ? "显示监控栏\t" : "隐藏监控栏\t") + showKey);
            if (!protectedScreen)
                Item(3, (!hidden && FullBar(c) ? "收起为微胶囊\t" : "展开监控栏\t") + expandKey);
            Item(50, foldedPin ? "固定展开（暂时收起）" : "固定展开", c.Horizon.Pinned);

            Sub("交互与位置");
            Item(54, "悬停 260 毫秒展开", c.Horizon.CeilingKiss);
            Item(4, "离开后自动收起", c.Dodge);
            Item(55, "展开后滚轮切换布局", c.Horizon.TopEdgeWheel);
            Item(56, "减少动画", c.ReduceMotion);
            if (peekRegistered) Info("按住 " + c.Horizon.PeekKey + " 临时查看");
            else Info("临时查看未启用");
            Item(0, "");
            for (int i = 0; i < screens.Count; i++)
                Item(100 + i, (i == 0 ? "主屏" : "副屏 " + i) + " · " + screens[i].Bounds.W + " × " + screens[i].Bounds.H, c.Monitor == i);
            Item(6, "顶部靠右", c.Dock == "top" && c.DockOffset == -1);
            Item(7, "底部居中", c.Dock == "bottom" && c.DockOffset == 5000);
            Item(57, "顶部居中", c.Dock == "top" && c.DockOffset == 5000);

            Sub("布局与主题");
            Item(5, "按场景切换布局", c.Auto);
            for (int i = 0; i < 3; i++) Item(10 + i, c.Profiles[i].Name, current == i);
            Item(0, "");
            string[] names = ["曜石", "瓷白", "纯黑"];
            int theme = ThemeManifest.Index(c.Profiles[current].Theme);
            for (int i = 0; i < names.Length; i++) Item(20 + i, names[i], i == theme);
            Item(23, "重新读取主题文件");
            Item(32, "轻量绘制", c.Lite);

            Sub("智能调度");
            Info(c.Brain.DryRun ? "仅模拟，记录判断" : s.Authority == "Active" ? "自动调度可用" : "只读观察");
            Item(40, "自动控温与恢复", c.Brain.Thermal);
            Item(41, "游戏期间让路", c.Brain.Games);
            Item(42, "影音播放期间让路", c.Brain.Media);
            Item(43, "游戏同屏隐藏", c.GamePassThrough);
            Item(1, "查看规则和调度记录");

            Sub("音频与无线设备");
            Info(Catalog.Info("audio", s).Split('\n')[0]);
            foreach (var line in s.Wireless.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Info(line);
            Item(1, "打开实时诊断");

            Sub("记录与导出");
            Item(9, "记录本地硬件数据", c.Logging);
            Item(30, "打开数据目录");
            Item(31, "保存三套顶栏预览");
            menu = m;
            Item(0, "");
            Item(44, "使用说明");
            Item(45, "检查更新…");
            Item(99, "退出 Pulse");

            // The sole GetCursorPos call: a user explicitly requested a context menu.
            menuCursorQueries++;
            if (!GetCursorPos(out var p)) return;
            nint owner = BarWindow;
            SetForegroundWindow(owner);
            uint id = TrackPopupMenu(m, 0x102, p.X, p.Y, 0, owner, 0);
            PostMessageW(owner, 0, 0, 0);
            switch (id)
            {
                case 1: OpenStudio(); break;
                case 2: Swap(); break;
                case 3: ToggleExpanded(); break;
                case 4: App.Edit(v => v.Dodge = !v.Dodge); break;
                case 5: App.Edit(v => v.Auto = !v.Auto); break;
                case 6: case 7: case 57:
                    App.Edit(v => { v.Dock = id == 7 ? "bottom" : "top"; v.DockOffset = id == 6 ? -1 : 5000; }); break;
                case 8: App.Command(s.Paused ? "resume" : "undo"); break;
                case 9: App.Edit(v => v.Logging = !v.Logging); break;
                case >= 10 and < 13: Choose((int)id - 10); break;
                case >= 20 and < 23: App.Edit(v => v.Profiles[current].Theme = ThemeManifest.Ids[(int)id - 20]); break;
                case 23: ReloadThemes(); break;
                case 30: OpenLocation(false); break;
                case 31: QueuePreview(); break;
                case 32: App.Edit(v => { v.Lite = !v.Lite; v.Optics = false; }); break;
                case 33: if (TemporaryLite && !c.Lite) RetryGraphics(); break;
                case 40: App.Edit(v => v.Brain.Thermal = !v.Brain.Thermal); break;
                case 41: App.Edit(v => v.Brain.Games = !v.Brain.Games); break;
                case 42: App.Edit(v => v.Brain.Media = !v.Brain.Media); break;
                case 43: App.Edit(v => v.GamePassThrough = !v.GamePassThrough); break;
                case 44: OpenLocation(true); break;
                case 45: CheckUpdates(); break;
                case 50: TogglePin(); break;
                case 51: if (Suppress() || hidden || page == null) OpenStudio(); else OpenBladeForSlot(-1); break;
                case 52: Stutter(); break;
                case 53:
                    if (target.Current) App.ProtectLastTarget(target.Id);
                    else Balloon("Pulse", "调度目标已变化，请核对后再点。", 1);
                    break;
                case 54: App.Edit(v => v.Horizon.CeilingKiss = !v.Horizon.CeilingKiss); break;
                case 55: App.Edit(v => v.Horizon.TopEdgeWheel = !v.Horizon.TopEdgeWheel); break;
                case 56: App.Edit(v => v.ReduceMotion = !v.ReduceMotion); break;
                case 99: Close(); break;
                case >= 100 when id - 100 < screens.Count:
                    App.Edit(v => { v.Monitor = (int)id - 100; v.Dock = "top"; v.DockOffset = -1; }); break;
            }
        }
        finally
        {
            DestroyMenu(m);
            fgHook?.NotifyOwnWindowActive(false);
            activeMenu = false;
        }
    }
}
