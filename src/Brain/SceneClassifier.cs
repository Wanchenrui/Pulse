#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pulse;

// A background service can cross the quiet threshold for one sample while the user
// is away. A real input, foreground game, playback or batch has its own immediate path.
internal struct IdleHold
{
    private long busySince, last;
    private bool checking;

    internal bool Keep(bool wasIdle, bool userAway, double cpu, double volume, long now)
    {
        if (!userAway || cpu is not (>= 0 and <= 100) || volume is not (>= 0 and <= 100))
        {
            this = default;
            return false;
        }
        bool quiet = cpu < 15 && volume < .20;
        if (quiet || !wasIdle)
        {
            this = default;
            return quiet;
        }
        if (!checking || now - last is < 0 or > 1800) busySince = now;
        last = now;
        checking = true;
        return now - busySince < 6000;
    }
}

internal sealed unsafe class SceneClassifier
{
    internal static readonly HashSet<string> Arena = new(StringComparer.OrdinalIgnoreCase)
    {
        "League of Legends.exe","Overwatch.exe","r5apex.exe","r5apex_dx12.exe","cs2.exe",
        "dota2.exe","TslGame.exe","VALORANT-Win64-Shipping.exe","RainbowSix.exe","RocketLeague.exe",
        "FortniteClient-Win64-Shipping.exe","ACS.exe"
    };
    private static readonly HashSet<string> other = new(StringComparer.OrdinalIgnoreCase)
    {
        "Client-Win64-Shipping.exe","TOTClient-Win64-Shipping.exe","PhantomBladeZero.exe","PhantomBladeZero-Win64-Shipping.exe",
        "PBZ-Win64-Shipping.exe","GenshinImpact.exe","YuanShen.exe","StarRail.exe",
        "ZenlessZoneZero.exe","b1-Win64-Shipping.exe","Cyberpunk2077.exe","eldenring.exe",
        "GTA5.exe","GTA5_Enhanced.exe","RDR2.exe"
    };
    private static readonly HashSet<string> browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe","msedge.exe","firefox.exe","brave.exe","opera.exe","vivaldi.exe","360se.exe","360chrome.exe",
        "chromium.exe","sogouexplorer.exe","QQBrowser.exe","browser.exe","Arc.exe","zen.exe","waterfox.exe"
    };
    private static readonly HashSet<string> players = new(StringComparer.OrdinalIgnoreCase)
    {
        "huyapc.exe","huyaclient.exe","bilibili.exe","douyin.exe","douyulive.exe","douyu.exe",
        "vlc.exe","mpv.exe","potplayermini64.exe","potplayermini.exe","wmplayer.exe",
        "mpc-hc64.exe","mpc-be64.exe","QQPlayer.exe","QyClient.exe","Youku.exe","QQLive.exe",
        "mpc-hc.exe","mpc-be.exe","Microsoft.Media.Player.exe","Video.UI.exe","PotPlayer.exe",
        "iQIYI.exe","DouyinLive.exe","HuyaLive.exe","BLive.exe","KuaiShou.exe"
    };
    private static readonly HashSet<string> renderHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2.exe","CefSharp.BrowserSubprocess.exe","WeChatAppEx.exe","WeChatPlayer.exe",
        "WeixinAppEx.exe","WeChatAppHost.exe","WeChatApp.exe","QtWebEngineProcess.exe",
        "webviewhost.exe","WebView2.exe","electron.exe","plugin-container.exe","browsercore.exe",
        "CloudMusic.exe","QQMusic.exe","Spotify.exe","foobar2000.exe",
        "wallpaper32.exe","wallpaper64.exe","wallpaperui.exe","wallpaperweb32.exe","wallpaperweb64.exe"
    };
    private static readonly HashSet<string> desktopUiTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe","dwm.exe","ShellExperienceHost.exe","StartMenuExperienceHost.exe","ApplicationFrameHost.exe",
        "SystemSettings.exe","Taskmgr.exe","mmc.exe","regedit.exe","SearchHost.exe","SearchApp.exe",
        "ChatGPT.exe","Codex.exe","Code.exe","devenv.exe","idea64.exe","rider64.exe","pycharm64.exe","clion64.exe",
        "powershell.exe","pwsh.exe","cmd.exe","WindowsTerminal.exe","conhost.exe","notepad.exe","notepad++.exe",
        "wallpaper32.exe","wallpaper64.exe","ToDesk.exe","WeChat.exe","QQ.exe","Telegram.exe",
        "DesktopMgr64.exe","DesktopMgr.exe","DeskGo.exe","Weixin.exe","WindowsTerminalPreview.exe"
    };
    private static readonly string[] mediaSites =
    {
        "哔哩哔哩","bilibili","虎牙","斗鱼","抖音","快手","哔哩直播","AcFun","视频号","西瓜视频",
        "网易CC","YY直播","YouTube","Twitch","Netflix","爱奇艺","腾讯视频","优酷"
    };
    private static readonly string[] libraries =
    {
        @"\steamapps\common\",@"\WeGameApps\",@"\Epic Games\",@"\XboxGames\",@"\Riot Games\",
        @"\Wuthering Waves Game\",@"\Overwatch\_retail_\",@"\HoYoPlay\games\",@"\GOG Galaxy\Games\"
    };
    private static readonly HashSet<string> skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe","dwm.exe","ShellExperienceHost.exe","ApplicationFrameHost.exe","obs64.exe",
        "steam.exe","steamwebhelper.exe","LeagueClient.exe","LeagueClientUx.exe","RiotClientServices.exe",
        "OWNeacClient.exe","EpicGamesLauncher.exe","Battle.net.exe","GameBar.exe","Codex.exe","Code.exe",
        "powershell.exe","pwsh.exe","WindowsTerminal.exe","wallpaper32.exe","wallpaper64.exe","ToDesk.exe"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Time; }

    [DllImport("user32.dll")] private static extern int GetLastInputInfo(ref LastInput input);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowTextW(nint h, char* buf, int length);

    private string previous = "", candidate = "", reason = "";
    private long since;
    private int lastGame, priorForeground;
    private long lastGameBirth;
    private IdleHold idle;

    internal WorkloadClass CurrentClass { get; private set; } = WorkloadClass.Daily;

    internal static bool Game(string name) => Arena.Contains(name) || other.Contains(name);
    internal static bool IsBrowser(string name) => browsers.Contains(name);
    internal static bool IsDesktopUiTool(string name) => desktopUiTools.Contains(name);
    internal static bool IsPlayerName(string name) => players.Contains(name);
    internal static bool IsLauncher(string name) => skip.Contains(name) ||
        name.Contains("launcher", StringComparison.OrdinalIgnoreCase) || name.Equals("WeGame.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool Guarded(string name) => name.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-Win64-Shipping_EAC.exe", StringComparison.OrdinalIgnoreCase)
        || name.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
        || name.Equals("BEService.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("start_protected_game.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("VALORANT.exe", StringComparison.OrdinalIgnoreCase);
    internal static bool IsPlayer(string name) => browsers.Contains(name) || players.Contains(name)
        || renderHosts.Contains(name) || name.Contains("BrowserSubprocess", StringComparison.OrdinalIgnoreCase)
        || name.Contains("webview2", StringComparison.OrdinalIgnoreCase);

    internal static WorkloadClass ToWorkload(string scene) => scene switch
    {
        "Competitive" => WorkloadClass.Competitive,
        "HeavyGame" => WorkloadClass.HeavyGame,
        "Media" => WorkloadClass.Media,
        "Compute" => WorkloadClass.Compute,
        "Idle" => WorkloadClass.Idle,
        _ => WorkloadClass.Daily
    };

    internal static int Foreground()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int pid);
        return pid;
    }

    internal static string Label(string scene) => scene switch
    {
        "Idle" => "锁屏或空闲",
        "Competitive" => "竞技游戏",
        "HeavyGame" => "大型游戏",
        "Media" => "直播影音",
        "Compute" => "密集计算",
        _ => "日常办公"
    };

    private static bool VideoTitle(int foreground, out bool live)
    {
        live = false;
        nint hwnd = GetForegroundWindow();
        GetWindowThreadProcessId(hwnd, out int pid);
        if (foreground == 0 || foreground != pid) return false;
        char* text = stackalloc char[768];
        int n = GetWindowTextW(hwnd, text, 768);
        if (n <= 0) return false;
        var title = new ReadOnlySpan<char>(text, n);
        foreach (string site in mediaSites)
        {
            if (!title.Contains(site, StringComparison.OrdinalIgnoreCase)) continue;
            live = title.Contains("直播", StringComparison.Ordinal) || title.Contains(" LIVE ", StringComparison.OrdinalIgnoreCase)
                || title.Contains(" - Twitch", StringComparison.OrdinalIgnoreCase);
            return true;
        }
        return false;
    }

    internal static bool InGameLibrary(string image)
    {
        if (image.Contains(@"\Games\", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string prefix in libraries) if (image.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsUserIdle()
    {
        LastInput input = new() { Size = 8 };
        return GetLastInputInfo(ref input) != 0 && unchecked((uint)Environment.TickCount - input.Time) >= 300000;
    }

    internal void Update(Sample s, ProcessBook book, long now)
    {
        JobRecord? fg = null;
        if (book.Ready) book.All.TryGetValue(s.ForegroundPid, out fg);
        string name = fg?.Name ?? "";
        bool active24 = s.ForegroundFrames && double.IsFinite(s.Fps) && s.Fps >= 24.0;
        bool library = false, media = s.ActivityFresh(now) && (s.MediaPlayback || s.MediaForeground), live = false;
        if (!s.Locked && fg != null)
        {
            if (!fg.Protected && !fg.Worker && !IsLauncher(name) && !IsPlayer(name) && !IsDesktopUiTool(name) && (active24 || s.Fullscreen))
            {
                library = InGameLibrary(fg.ImagePath());
                if (library && (s.Fullscreen || active24)) fg.LibraryGame = true;
            }
            if (!media && (IsBrowser(fg.Name) || players.Contains(fg.Name)))
            {
                bool site = VideoTitle(fg.Id, out live);
                // A global decoder counter may belong to animated wallpaper or another monitor.
                bool decoded = s.ActivityFresh(now) && Array.IndexOf(s.DecodePids, fg.Id) >= 0;
                bool sound = s.AudioPeak >= .20 && (s.ActivityFresh(now) ? Array.IndexOf(s.AudioPids, fg.Id) >= 0 : site);
                media = decoded || (site && sound) || (players.Contains(fg.Name) && (sound || s.Fullscreen && active24));
            }
        }

        // Day-0 behavioral game classification (Contract §5.2):
        // Sustained DXGI/D3D9 Present >= 24 FPS on non-browser/non-IDE/non-shell/non-protected foreground,
        // corroborated by fullscreen, game-library path, or GPU load >= 25%.
        bool behavioralGame = fg != null && !s.MediaForeground && !fg.Protected && !fg.Worker && !IsPlayer(name)
            && !IsDesktopUiTool(name) && !JobSafety.IsShell(name) && !IsLauncher(name) && active24
            && (s.Fullscreen || library || fg.LibraryGame || s.Gpu >= 25.0);
        if (fg != null) fg.BehavioralGame = behavioralGame;
        bool likelyGame = fg != null && (fg.IsGame || (fg.GameGuard && active24 && !JobSafety.IsAntiCheatOrSystem(name))
            || library || fg.LibraryGame || behavioralGame);

        s.GameForeground = likelyGame && !s.Locked;
        s.GamePresent = !book.Ready || book.RunningGameId > 0 || likelyGame;

        string raw = "Daily";
        string why = "未检测到游戏、播放或密集计算";
        if (s.Locked)
        {
            raw = "Idle";
            why = "会话锁定或显示器关闭";
        }
        else if (!book.Ready)
        {
            why = "进程快照不可用，暂停后台调度";
        }
        else if (likelyGame && fg != null)
        {
            lastGame = fg.Id;
            lastGameBirth = fg.Birth;
            raw = Arena.Contains(name) || (active24 && s.Fps >= (previous == "Competitive" ? 110.0 : 120.0))
                ? "Competitive" : "HeavyGame";
            why = fg.IsGame ? "已识别前台游戏进程" :
                library || fg.LibraryGame ? "游戏库内活跃渲染" :
                "行为识别前台 3D 渲染 (≥24 FPS)";
        }
        else if (media)
        {
            raw = "Media";
            why = s.MediaPlayback && !s.MediaForeground ? "其他窗口正在播放，保护音视频进程"
                : live ? "前台直播与音频活动" : "播放器或视频站点及音频／解码活动";
        }
        else if (s.WorkerCores >= 2.5)
        {
            raw = "Compute";
            why = "后台计算占用至少 2.5 个逻辑核";
        }
        else if (idle.Keep(previous == "Idle", IsUserIdle(), s.Cpu, s.AudioPeak, now))
        {
            raw = "Idle";
            why = "已超过 5 分钟没有键鼠输入";
        }
        if (raw != "Idle" || s.Locked) idle = default;
        SetScene(s, raw, why, now, raw == "Media" && s.MediaPlayback && !s.MediaForeground ? "" : name, active24);
    }

    internal bool EstablishedGame(ProcessBook book)
    {
        return book.Ready && lastGame > 0 && book.All.TryGetValue(lastGame, out var game)
            && game.Birth == lastGameBirth && (game.IsGame || game.LibraryGame || game.GameGuard || game.BehavioralGame);
    }

    internal void SetScene(Sample s, string raw, string why, long now, string name, bool active)
    {
        if (candidate != raw || now < since) { candidate = raw; since = now; }
        // Presentation hysteresis is independent of the immediate protection gates above.
        long dwell = raw is "Competitive" or "HeavyGame" ? 1800 :
            previous is "Media" or "Competitive" or "HeavyGame" ? 8000 :
            raw == "Media" ? 2500 : raw == "Compute" ? 4000 : 3000;
        if (previous == "" || s.Locked || previous == "Idle" || now - since >= dwell) previous = raw;
        if (previous == raw && (priorForeground != s.ForegroundPid || reason.Length == 0 || !reason.StartsWith(why, StringComparison.Ordinal)))
        {
            priorForeground = s.ForegroundPid;
            reason = why;
            if (name.Length != 0 && raw is "Competitive" or "HeavyGame" or "Media")
                reason += " · " + name + (active ? " · 前台提交" : "") + (s.Fullscreen ? " · 全屏" : "");
        }
        s.Scene = previous;
        s.SceneName = Label(previous);
        s.SceneReason = reason;
        CurrentClass = ToWorkload(previous);
    }
}
