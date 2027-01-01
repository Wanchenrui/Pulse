#nullable enable
using System.Diagnostics;
using System.Reflection;

namespace Pulse;

internal static partial class ControllerReplay
{
    // Expected first admission and first release in milliseconds. Zero denotes
    // an event that did not occur within the scripted observation period.
    private static readonly (int Start, int Stop, string Cases)[] Guards =
    [
        (0, 0, "refused failed unknownPresenter"),
        (3000, 63000, "learningOff custom customDrop hot"),
        (4600, 14720, "fastPoll"),
        (5000, 5770, "noScanAudio noScanWhite noScanParent noScanExempt noScanVisible noScanFocus noScanEncoder"),
        (5000, 6000, "lateManual lateAudio lateWhitelist lateAncestor lateVisible lateSession lateRebirth " +
                     "latePresenter latePause activityGap slowTail mediaLateAudio lateChain"),
        (5000, 9000, "frameGap mediaLoss lateGpu"),
        (5000, 10000, "weak sharedIdle"),
        (5000, 15000, "normal stutter shortDip over64 at64 noScanBefore secondary lag1 media onceGpu onceDpc " +
                      "lastManual lastAudio lastWhite lastPID lastChain lastPause lastGpu lastDpc afterDip"),
        (5000, 15500, "backward"),
        (5000, 65000, "uncertain lateNearGood"),
        (5200, 15600, "slowPoll"),
        (6000, 9000, "stableP99Drop"),
        (6000, 10000, "lateRemote lateDpc lateDisk lateLoading"),
        (6000, 11000, "warmWeak lock87 lock80 lock65 lockFast"),
        (6000, 16000, "warm lockHealthy"),
        (9000, 19000, "coldStale"),
        (31000, 32000, "antiDrop antiWorse antiRemote antiAudio"),
        (31000, 91000, "anti"),
        (47000, 107000, "antiStale antiShort"),
        (61000, 0, "antiFocus antiSimulation antiNewChain"),
        (61000, 121000, "antiGap")
    ];

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Image = typeof(JobRecord).GetField("path", Private)!;
    private static readonly FieldInfo Role = typeof(JobRecord).GetField("nonRenderer", Private)!;
    private static readonly FieldInfo Window = typeof(AdaptivePolicy).GetField("window", Private)!;
    private static readonly ContextIdentity Game = new(157, 100000, 10, 150, ThermalStage.Normal, true, false, 201, 100100);

    private static JobRecord Worker(int slot, long birth, string name = "cl.exe", int parent = 900001)
    {
        var worker = new JobRecord(900020 + slot, birth, name)
            { HasValidCpuDelta = true, HardFaultsPerSec = 0, Parent = parent };
        Image.SetValue(worker, Path.Combine(OfflineFiles.Root, name));
        Role.SetValue(worker, true);
        return worker;
    }

    private static void SeedBook(ProcessBook book, in ContextIdentity id, int count, string name)
    {
        typeof(ProcessBook).GetProperty("Ready", Private)!.SetValue(book, true);
        typeof(ProcessBook).GetProperty("ForegroundKnown", Private)!.SetValue(book, true);
        book.All[id.Pid] = new JobRecord(id.Pid, id.Birth, "game.exe");
        if (name != "unknownPresenter")
            book.All[id.Presenter] = new JobRecord(id.Presenter, id.PresenterBirth, "presenter.exe") { Parent = id.Pid };
        book.All[900001] = new JobRecord(900001, 1, "MSBuild.exe") { Parent = 900002 };
        book.All[900002] = new JobRecord(900002, 1, "explorer.exe");
        for (int k = 0; k < count; k++) book.All[900020 + k] = Worker(k, 1000 + k);
        if (count > 60) book.All[900120] = Worker(100, 6000, "clang.exe", 900002);
        if (name == "refused") JobNative.RefusedPid = 900021;
        if (name == "failed") JobNative.FailedPid = 900021;
    }

    private static Sample Reading(int now, in ContextIdentity id) => new()
    {
        ForegroundPid = id.Pid, ForegroundFrames = true, GameForeground = true, PresentPid = id.Presenter,
        FrameEpoch = id.Epoch, FrameChain = id.Chain, FrameCount = 300,
        FrameSampleQpc = (now - 80L) * Stopwatch.Frequency / 1000,
        FramePublishQpc = (now - 79L) * Stopwatch.Frequency / 1000,
        Fps = 100, Low = 100, P50 = 9, P95 = 10, P99 = 10, PhiStutter = 0,
        ActivityStamp = now, PCore = 76, ECore = 49, Cpu = 57, Gpu = 48, Commit = 59, Down = 700
    };

    private static void Script(string name, int tick, int dt, Sample s, ProcessBook book, BrainConfig config,
        ref ContextIdentity id, HashSet<(int, long)> exempt)
    {
        if (name == "antiShort" && tick == 16) s.PCore = 26;
        if (name == "antiStale" && tick == 16 || name == "coldStale" && tick <= 4) s.FrameTimingExpired = true;
        if (config.AntiHijack || name == "stutter") s.PhiStutter = .041;
        if (tick <= 3 && (name is "warm" or "warmWeak" or "stableP99Drop" or "lateRemote" or "lateDpc" or
            "lateLoading" or "lateDisk" || name.StartsWith("lock", StringComparison.Ordinal))) s.PCore = 50;
        if (name == "uncertain" && dt == 0) s.P99 = tick % 2 == 0 ? 10 : 15;
        if (name is "media" or "mediaLoss" or "mediaLateAudio" or "lag1")
        {
            s.GameForeground = false;
            s.MediaForeground = s.MediaPlayback = true;
            s.Fps = name == "lag1" ? 24 : 30;
            s.P50 = 1000 / s.Fps;
            s.P95 = name == "lag1" ? 44 : 34;
            s.P99 = name == "lag1" ? 180 : 120;
            s.FrameCount = (int)(3 * s.Fps);
            s.PhiStutter = .04;
            s.Low = double.NaN;
        }
        if (dt <= 0) return;
        switch (name)
        {
            case "antiWorse": s.P99 = 26; s.Low = 38; break;
            case "lock87" or "lock80" or "lock65" or "lockHealthy" or "lockFast":
                s.Fps = name switch { "lock87" => 87, "lock80" => 80, "lock65" => 65, "lockFast" => 127, _ => 100 };
                s.FrameCount = (int)(3 * s.Fps);
                s.P95 = s.P99 = 1000 / s.Fps;
                s.Low = s.Fps;
                if (dt >= 2000) s.P50 = s.P95;
                break;
            case "antiRemote" or "lateRemote": s.Remote = true; break;
            case "lateDisk": s.Disk1Ms = 80; s.Disk1Queue = 8; break;
            case "lateLoading": s.IsLoadingScreen = true; break;
            case "stableP99Drop": s.P99 = 13; s.Low = 1000d / 13; break;
            case "lateManual": JobNative.ManualPid = 900020; break;
            case "noScanAudio" or "lateAudio" or "antiAudio" or "mediaLateAudio": s.AudioPids = [900020]; break;
            case "noScanWhite" or "lateWhitelist": config.Whitelist = ["cl.exe"]; break;
            case "noScanParent" or "lateAncestor": config.Whitelist = ["MSBuild.exe"]; break;
            case "noScanVisible" or "lateVisible": s.VisiblePids = [900022]; break;
            case "noScanExempt" or "lateSession": exempt.Add((900021, 1001)); break;
            case "lateRebirth" when dt == 1000: book.All[900022] = Worker(2, 50000 + tick); break;
            case "latePresenter" when dt == 1000:
                book.All[id.Presenter] = new JobRecord(id.Presenter, id.PresenterBirth + 100, "presenter.exe") { Parent = id.Pid };
                break;
            case "noScanFocus": book.ObserveForeground(900020, 1000, s.ActivityStamp); break;
            case "noScanEncoder": s.EncodePids = [900020]; break;
            case "latePause": s.Paused = true; break;
            case "activityGap": s.ActivityStamp = 0; break;
            case "frameGap": s.FrameTimingExpired = true; break;
            case "slowTail": s.P99 = 20; s.Low = 50; s.PhiStutter = .04; break;
            case "secondary": s.MediaPlayback = true; break;
            case "mediaLoss": s.Loss = 3; break;
            case "lateGpu": case "onceGpu" when dt == 1000: s.Gpu = 87; break;
            case "lateDpc": case "onceDpc" when dt == 1000: s.Dpc = 25; break;
            case "lateChain" when dt == 1000: id = id with { Chain = id.Chain + 1 }; break;
            case "lastManual" when dt >= 10000: JobNative.ManualPid = 900020; break;
            case "lastAudio" when dt >= 10000: s.AudioPids = [900020]; break;
            case "lastWhite" when dt >= 10000: config.Whitelist = ["cl.exe"]; break;
            case "lastPID" when dt == 10000: book.All[900021] = Worker(1, 50000 + tick); break;
            case "lastChain" when dt == 10000: id = id with { Chain = id.Chain + 1 }; break;
            case "lastPause" when dt >= 10000: s.Paused = true; break;
            case "lastGpu" when dt >= 10000: s.Gpu = 89; break;
            case "lastDpc" when dt >= 10000: s.Dpc = 25; break;
            case "lateNearGood": case "afterDip" when dt >= 5000: s.P99 = 9.25; s.Low = 1000d / s.P99; break;
        }
    }

    private static void Load(string name, int dt, Sample s, ProcessBook book, int count, bool anti, bool custom)
    {
        double cores = name switch
        {
            "antiDrop" when dt > 0 => .11,
            _ when anti => .61,
            "customDrop" when dt > 0 => .29,
            _ when custom => .91,
            _ when count > 60 => .11,
            "weak" or "warmWeak" when dt > 0 => .11,
            "sharedIdle" when dt > 0 => .09,
            "shortDip" or "afterDip" when dt is > 0 and <= 3000 => .11,
            _ => .25
        };
        s.WorkerCores = 0;
        for (int k = 0; k < count; k++) s.WorkerCores += book.All[900020 + k].Cores = cores;
        if (count > 60) s.WorkerCores += book.All[900120].Cores = .90;
    }
}
