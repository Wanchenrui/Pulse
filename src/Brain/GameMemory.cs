#nullable enable
using System;
using System.Collections.Generic;

namespace Pulse;

// Track a single uninterrupted foreground stream. A large commit charge is a
// warning, never sufficient to touch an application's physical page priority.
internal sealed class GameMemory
{
    private long first = -1;
    private int pid;
    private ulong epoch, chain;
    private FrameStamp last = FrameStamp.None;
    internal const int SettleMs = 12000;

    internal static double Margin(double physicalGiB, double commit)
    {
        if (!double.IsFinite(physicalGiB) || physicalGiB < 4 || !(commit is >= 0 and <= 100)) return double.NaN;
        return Math.Clamp(physicalGiB * (commit >= 90 ? .1875 : .15625), 1.25, commit >= 90 ? 6 : 5);
    }

    internal static bool Safe(Sample s, long now) =>
        s.GameForeground && s.Scene is "Competitive" or "HeavyGame" && s.ForegroundPid > 0 &&
        s.PresentPid == s.ForegroundPid && s.FrameEpoch != 0 && s.FrameChain != 0 &&
        s.ActivityFresh(now) && s.ComparableFrames && s.FrameSampleQpc > 0 &&
        s.Fps is > 0 and <= 2000 && s.P50 > 0 && s.P99 >= s.P50 && s.P99 <= Math.Max(35, 2.5 * s.P50) &&
        s.PhiStutter is >= 0 and < .02 && !LearningWindow.Confounded(s) &&
        !s.MediaPlayback && !s.MediaForeground && s.DecodePids.Length == 0 && s.EncodePids.Length == 0 &&
        !(s.NvEnc >= 1 || s.NvDec >= 1) && (s.AudioPids.Length != 0 || s.AudioPeak is >= 0 and < .20);

    internal static bool AttributedAudio(Sample s, Dictionary<int, JobRecord> all)
    {
        // Permit an identified game or voice session. Each audio PID and its
        // process family are independently excluded from the candidate set.
        foreach (int id in s.AudioPids)
            if (id <= 0 || !all.TryGetValue(id, out var row) || !row.MediaProtected) return false;
        return true;
    }

    internal bool Stable(Sample s, bool eligible, long now)
    {
        FrameStamp stamp = new(s, now);
        if (!eligible || !Safe(s, now) || !stamp.Valid)
        {
            first = -1;
            return false;
        }
        if (first < 0 || pid != s.ForegroundPid || epoch != s.FrameEpoch || chain != s.FrameChain ||
            !stamp.Follows(last) || Math.Abs(last.P50 / s.P50 - 1) > .30)
            first = now;
        last = stamp;
        pid = s.ForegroundPid;
        epoch = s.FrameEpoch;
        chain = s.FrameChain;
        return now - first >= SettleMs;
    }

    internal static bool Candidate(JobRecord row, long now, bool playing = true)
    {
        if (row.Protected || row.GameGuard || row.IsCompanion || row.LibraryGame || row.BehavioralGame ||
            row.Visible || row.RecentForeground || row.RecentFamily || row.MediaProtected || row.HasChildren ||
            row.ColdSinceMs < 0 || now - row.ColdSinceMs < 180000 || !row.HasValidCpuDelta ||
            !(row.Cores is >= 0 and < .02) || row.HardFaultsPerSec != 0 ||
            !(row.FaultsPerSec is >= 0 and <= 512) || row.ResidentBytes < (48L << 20)) return false;

        // Prefer an idle process that is still adding pages. A large static
        // allocation alone cannot be made smaller by changing the default.
        if (!playing) return true;
        return row.LastGrowth >= 0 && now - row.LastGrowth is >= 0 and <= 60000 &&
            row.NewPagesMiB >= (row.ResidentBytes >= (96L << 20) ? .25 : 4);
    }

    internal static double Score(JobRecord row, long now)
    {
        double size = Math.Min(1024, row.ResidentBytes / 1048576d);
        double dwell = Math.Clamp((now - row.ColdSinceMs) / 600000d, .3, 1);
        return Math.Min(96, row.NewPagesMiB) * 16 + Math.Sqrt(size) * (.5 + .5 * dwell);
    }

    private static JobRecord? Root(JobRecord row, ProcessBook book)
    {
        for (int i = 0; i < 48; i++)
        {
            if (!book.TryParent(row, out var parent) || JobSafety.IsShell(parent.Name)) return row;
            row = parent;
        }
        return null;
    }

    private static bool Reserved(JobRecord r)
    {
        if (r.Protected || r.IsCompanion || r.IsGame || r.LibraryGame || r.BehavioralGame ||
            SceneClassifier.IsBrowser(r.Name) || SceneClassifier.IsLauncher(r.Name) ||
            SceneClassifier.IsDesktopUiTool(r.Name) || JobSafety.Compiler(r.Name)) return true;
        var n = r.Name.AsSpan();
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        return n.StartsWith("wsl", ci) || n.StartsWith("vmware", ci) || n.StartsWith("vmmem", ci) ||
            n.StartsWith("docker", ci) || n.StartsWith("vmwp", ci) || n.StartsWith("WeChat", ci) ||
            n.StartsWith("Riot", ci) || n.StartsWith("League", ci) || n.StartsWith("LolAI", ci) ||
            n.StartsWith("icreateLol", ci) || n.StartsWith("SteelSeries", ci) || n.StartsWith("ASUS", ci) ||
            n.StartsWith("DeepSeek", ci) || n.StartsWith("dsh-", ci) || n.StartsWith("wallpaper", ci);
    }

    internal static bool FamilyQuiet(JobRecord row, ProcessBook book, int foreground, BrainConfig c,
        HashSet<(int Pid, long Birth)> exempt)
    {
        if (Reserved(row)) return false;
        JobRecord? root = Root(row, book);
        if (root == null) return false;
        foreach (var r in book.All.Values)
        {
            if (r == row || Root(r, book) != root) continue;
            if (r.Id == foreground || r.Visible || r.RecentForeground || r.RecentFamily || r.MediaProtected ||
                Reserved(r) || JobSafety.Exempt(r, c.Whitelist, exempt) || !r.HasValidCpuDelta ||
                r.ColdSinceMs < 0 || r.HardFaultsPerSec != 0) return false;
        }
        return true;
    }
}
