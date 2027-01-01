#nullable enable
namespace Pulse;

// Production ProcessBook activity, CPU scheduling, memory admission, safety,
// persistence and release with a substituted native boundary and no live PIDs.
internal static partial class ControllerReplay
{
    private static void MemoryTests()
    {
        string[] blocked = ("ample commitAlone fleeting duration disk encoder decode unknownAudio video " +
            "noFrames wrongFrame chain glitch fault foreground visible family playing protected partialAudio dormant " +
            "white session noDelta cold stale source staleIO renderer original disabled games shield " +
            "dry cpu locked unknownTotal remote heat pause custom reborn " +
            "chrome.exe QQ.exe ChatGPT.exe icreateLol.exe LeagueClient.exe LeagueClientUxRender.exe").Split(' ');
        string[] retract = ("wake audio focus fault stutter busy visible whitelist manual exempt pause dry " +
            "disabled risk loading epoch loss disk io partialAudio familyFault").Split(' ');
        JobNative.MemoryTest = true;
        try
        {
            foreach (string label in blocked) MemoryRun(label, false, 0);
            foreach (string label in retract) MemoryRun(label, true, 19);
            MemoryRun("full", false, 63);
            MemoryRun("relief", false, 34);
            MemoryRun("change", false, 63);
        }
        finally { JobNative.MemoryTest = false; JobNative.Clear(); }
        Console.Error.WriteLine($"Memory checks passed: {blocked.Length} excluded, {retract.Length} interrupted, 3 bounded.");
    }

    private static void MemoryRun(string name, bool interrupt, int expectedStop)
    {
        string test = "memory " + (interrupt ? "interrupt " : "") + name;
        JobNative.Clear();
        JobNative.Original = 5;
        OfflineFiles.Writes.Clear();
        Clock = 0;
        using var book = new ProcessBook();
        using var audit = new BrainAudit(OfflineFiles.Root);
        using var scheduler = new HybridJobScheduler(OfflineFiles.Root, audit);
        book.Learning = scheduler.Learning;
        SeedBook(book, Game, 0, "");
        var mem = new MemoryShield();
        var config = new BrainConfig { DryRun = false, QosHealer = false, AntiHijack = false,
            JobGovernor = false, Spillover = false };
        var exempt = new HashSet<(int, long)>();
        string image = name.EndsWith(".exe", StringComparison.Ordinal) ? name :
            name == "protected" ? "Discord.exe" : "quietapp.exe";
        var row = Worker(0, 111, image, 900002);
        if (name == "familyFault")
        {
            // A sibling wakes while the target faults. Restore without teaching
            // the policy that normal interaction is a harmful memory rebound.
            var host = Worker(2, 60, "trayhost.exe", 900002);
            var sibling = Worker(3, 70, "quietview.exe", host.Id);
            host.HasChildren = true;
            host.ColdSinceMs = sibling.ColdSinceMs = 1;
            book.All[host.Id] = host;
            book.All[sibling.Id] = sibling;
            row.Parent = host.Id;
        }
        row.ColdSinceMs = 1;
        row.ResidentBytes = 149L << 20;
        row.PrivateBytes = 1000L << 20;
        row.FaultsPerSec = 1;
        row.NewPagesMiB = 6;
        row.LastGrowth = 236000;
        book.All[row.Id] = row;
        // Different process with larger private commit and less private RAM.
        if (name == "change")
        {
            var other = Worker(1, 112, "staticapp.exe", 900002);
            other.ResidentBytes = 100L << 20;
            other.PrivateBytes = 2500L << 20;
            other.ColdSinceMs = 1;
            other.FaultsPerSec = 0;
            book.All[other.Id] = other;
        }
        int started = 0, stopped = 0;
        for (int tick = 1; tick <= 70; tick++)
        {
            int now = 240000 + tick * 1000;
            Clock = now;
            var s = Reading(now, Game);
            s.Evidence = FrameEvidence.Valid;
            s.Time = now;
            s.GamePresent = true;
            s.PresentPid = s.ForegroundPid;
            s.Scene = "Competitive";
            s.Available = 4.5;
            s.Total = 31.76;
            s.Commit = 86;
            s.Limit = 44;
            s.ProcessScanStamp = now;
            s.WorkerCores = 0;
            s.AudioPids = [Game.Pid];
            s.AudioAttributionComplete = true;
            s.AudioPeak = .7;
            s.Disk1Queue = 0;
            s.Disk1Ops = 0;
            bool cpuFirst = false;
            if (!interrupt || tick >= 19)
            {
                switch (name)
                {
                    case "ample": s.Available = 8; break;
                    case "commitAlone": s.Available = 7; s.Commit = 99; break;
                    case "fleeting": if (tick % 5 == 0) s.Available = 7; break;
                    case "duration": if (tick % 12 == 0) s.IsLoadingScreen = true; break;
                    case "disk": s.Disk1Queue = .3; break;
                    case "encoder": s.EncodePids = [900001]; break;
                    case "decode": s.DecodePids = [900001]; break;
                    case "unknownAudio": s.AudioPids = [77777]; break;
                    case "video": s.MediaPlayback = true; break;
                    case "noFrames": s.FrameCount = 0; break;
                    case "wrongFrame": s.PresentPid = 201; break;
                    case "chain": s.FrameChain = (ulong)tick; break;
                    case "glitch": s.AudioGlitch = true; break;
                    case "fault": row.HardFaultsPerSec = 3; break;
                    case "familyFault":
                        row.HardFaultsPerSec = 3;
                        row.ColdSinceMs = -1;
                        book.All[900023].ColdSinceMs = -1;
                        book.All[900023].Cores = .8;
                        break;
                    case "visible": s.VisiblePids = [row.Id]; break;
                    case "foreground": row.LastForeground = now; break;
                    case "family": row.Parent = 900001; s.VisiblePids = [900001]; break;
                    case "playing": case "audio": s.AudioPids = [Game.Pid, row.Id]; break;
                    case "white": case "whitelist": config.Whitelist = [row.Name]; break;
                    case "session": case "exempt": exempt.Add((row.Id, row.Birth)); break;
                    case "noDelta": row.HasValidCpuDelta = false; break;
                    case "cold": row.ColdSinceMs = now - 179999; break;
                    case "stale": s.ProcessScanStamp -= 1800; break;
                    case "partialAudio": s.AudioAttributionComplete = false; break;
                    case "dormant": row.NewPagesMiB = 0; break;
                    case "source": s.ActivityStamp = now - 4100; break;
                    case "staleIO": s.Disk1Ops = double.NaN; break;
                    case "renderer": Role.SetValue(row, false); break;
                    case "original": JobNative.Original = 4; break;
                    case "disabled": config.GameMemory = false; break;
                    case "games": config.Games = false; break;
                    case "shield": config.MemoryShield = false; break;
                    case "dry": config.DryRun = true; break;
                    case "cpu": case "busy": s.WorkerCores = .8; break;
                    case "locked": s.Locked = true; break;
                    case "unknownTotal": s.Total = double.NaN; break;
                    case "remote": s.Remote = true; break;
                    case "heat": case "custom": cpuFirst = true; break;
                    case "pause": s.Paused = true; break;
                    case "reborn": book.All[row.Id] = Worker(0, 2000 + tick, row.Name, 900002); break;
                    case "wake": row.Cores = .7; row.ColdSinceMs = -1; break;
                    case "io": row.ColdSinceMs = -1; break;
                    case "focus": s.ForegroundPid = row.Id; break;
                    case "stutter": s.PhiStutter = .03; break;
                    case "manual": JobNative.ManualPid = row.Id; break;
                    case "risk": s.HardwareNoise = true; break;
                    case "loading": s.IsLoadingScreen = true; break;
                    case "epoch": s.FrameEpoch++; break;
                    case "loss": s.FrameTimingExpired = true; break;
                    case "relief": if (tick >= 19) s.Available = 8; break;
                    case "change": if (tick >= 25) row.ResidentBytes = 125L << 20; break;
                }
            }
            book.RefreshActivity(s, now);
            mem.Prepare(s, book, now, config, config.DryRun, config.DryRun ? AuthorityState.Observer : AuthorityState.Active,
                false, 0, 0, 0, scheduler, exempt, audit, cpuFirst);
            scheduler.Tick(s, book, now, config, "game", config.DryRun, true, s.Paused,
                ThermalStage.Normal, s.FrameEpoch, s.FrameChain, Game.Birth, exempt, false, s.PresentPid);
            mem.Finish(s, book, now, config, scheduler, exempt, audit);
            if (scheduler.Live.Memory != 0)
            {
                if (started == 0) started = tick;
                Require(scheduler.Count == 1 && scheduler.ActiveLeases[0].Pid == row.Id, test + " unexpected target");
                Require(!mem.FastExit(config, Game.Epoch, Game.Pid, Game.Chain, Game.Pid, true, 0) &&
                    mem.FastExit(config, Game.Epoch + 1, Game.Pid, Game.Chain, Game.Pid, true, 0) &&
                    mem.FastExit(config, Game.Epoch, Game.Pid, Game.Chain, Game.Pid, false, 0) &&
                    mem.FastExit(config, Game.Epoch, Game.Pid, Game.Chain + 1, Game.Pid, true, 0) &&
                    mem.FastExit(config, Game.Epoch, Game.Pid, Game.Chain, 201, true, 0) &&
                    mem.FastExit(config, Game.Epoch, Game.Pid, Game.Chain, Game.Pid, true, .03), test + " fast protection");
            }
            else if (started > 0 && stopped == 0) stopped = tick;
        }
        Require(started == (expectedStop == 0 ? 0 : 18) && expectedStop == stopped,
            $"{test} actual {started}/{stopped} expected stop {expectedStop} last {mem.Describe(310000).Detail}");
        var match = mem.Describe(310000).Match;
        Require(name is "locked" or "unknownTotal" ? match == null :
            match?.Actions == (expectedStop == 0 || interrupt && name == "focus" ? 0 : 1), test + " match count");
        Require(scheduler.Count == 0 && JobNative.Applied == JobNative.Restored &&
            JobNative.Applied == (expectedStop == 0 ? 0 : 1), test + " cooldown or restoration");
        if (interrupt && name is "fault" or "familyFault")
        {
            var profile = scheduler.Learning.Model.Find(row.ImageKey);
            Require(profile != null && profile.MemoryRebounds == (name == "fault" ? 1 : 0),
                test + " incorrect rebound count " + profile?.MemoryRebounds);
        }
        if (name == "change") Require(mem.Describe(310000) is { BeforeMiB:149, NowMiB:125, Seconds:45 }, test + " observation");
    }
}
