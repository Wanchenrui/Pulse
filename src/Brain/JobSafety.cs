#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Pulse;

internal enum MutationPurpose : byte
{
    Packing = 0,
    Spillover = 1,
    AntiHijack = 2,
    QosHeal = 3,
    MemoryShield = 4,
    JobGovernor = 6
}

internal enum MutationDisposition : byte
{
    Allowed = 0,
    DenyProtected = 1,
    DenyGame = 2,
    DenyCompanion = 3,
    DenyForeground = 4,
    DenySelfOrChild = 5,
    DenyExempt = 6,
    DenyIdentityMismatch = 7,
    DenyForeignUserOrSession = 8,
    DenyTreeConflict = 9,
    DenyNotProven = 10,
    DenyAlreadyLeased = 11,
    DenyQuarantined = 12,
    DenyRetryDelay = 13,
    DenyLeafConditions = 14
}

/// <summary>
/// Shared safety gate for process hints. Only verified, headless computational leaves
/// can advance to CPU sets or Job membership. Audio/video and the interactive desktop
/// are protected across CPU, memory, priority repair and governor routes.
/// </summary>
internal static unsafe class JobSafety
{
    internal const uint AccessReadOnly = 0x1000;   // PROCESS_QUERY_LIMITED_INFORMATION
    internal const uint AccessReadQuery = 0x1400;  // QUERY_INFORMATION | QUERY_LIMITED_INFORMATION
    internal const uint AccessSetInfo = 0x1200;    // SET_INFORMATION | QUERY_LIMITED_INFORMATION
    internal const uint AccessSetCpuSets = 0x3000; // SET_LIMITED_INFORMATION | QUERY_LIMITED_INFORMATION
    internal const uint AccessSetIo = 0x1600;      // SET_INFORMATION | QUERY_INFORMATION | QUERY_LIMITED_INFORMATION
    internal const uint AccessAssignJob = 0x1101;  // SET_QUOTA | TERMINATE | QUERY_LIMITED_INFORMATION (required by AssignProcessToJobObject)
    internal const uint AccessSynchronize = 0x00100000;

    private const uint STILL_ACTIVE = 259;
    private const uint WAIT_TIMEOUT = 0x102;

    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint OpenProcess(uint rights, int inherit, int pid);
    [DllImport("kernel32.dll")] internal static extern int CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern int GetProcessTimes(nint p, out long created, out long ended, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern int GetExitCodeProcess(nint p, out uint exitCode);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern int QueryFullProcessImageNameW(nint p, uint flags, char* buf, ref uint length);
    [DllImport("kernel32.dll")] private static extern int ProcessIdToSessionId(int pid, out uint session);
    [DllImport("advapi32.dll")] private static extern int OpenProcessToken(nint process, uint rights, out nint token);
    [DllImport("advapi32.dll")] private static extern int GetTokenInformation(nint token, int type, byte* buffer, uint bytes, out uint returned);
    [DllImport("advapi32.dll")] private static extern int EqualSid(nint a, nint b);

    private static readonly StringComparison ci = StringComparison.OrdinalIgnoreCase;
    private static readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
    private static readonly string systemApps = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\WindowsApps\";

    // Anti-cheat & game launchers/overlays (hands-off for all mutations).
    private static readonly string[] antiCheatOrSystem =
    {
        "anticheat","anti-cheat","easyanticheat","easycheat","vgtray","vgc.exe","vgk","vanguard","battleye","beservice",
        "riotclient","leagueclient","steam","epicgames","wegame","gamebar","gameoverlay","battle.net","blizzard",
        "tencent","ace-","ace_guard","tguard","faceit","nprotect","xigncode","punkbuster",
        "svchost","services.exe","wininit.exe","lsass.exe","csrss.exe","smss.exe","winlogon.exe","taskhostw",
        "dwm.exe","conhost.exe","searchindexer.exe","sihost.exe","fontdrvhost","shellexperiencehost","systemsettings",
        "ctfmon","runtimebroker","startmenuexperiencehost","textinputhost","wininit","wudfhost",
        "nvidia","nvcontainer","nvsphelper","lghub","razer",
        "pulse.exe","pulse3.exe","pulse4.exe","pulse.daemon.exe","pulse.hud.exe","pulse.studio.exe","performancebar.exe","hwinfo"
    };

    // Audio, voice, capture, and network proxy companions (never downgraded or trimmed).
    private static readonly string[] companions =
    {
        "audiodg","deskaudio","steelseriessonar","sonar","discord","teamspeak","voice","obs64",
        "proxy","sing-box","mihomo","clash","v2ray","xray","机场",
        "sunlogin","oray","obs-browser","obs-ffmpeg","nvenc","nvbroadcast","rtss","presentmon",
        "jianying","capcut","premiere","afterfx","handbrake","mediaencoder","screenrecorder"
    };

    // Desktop shells that must never be trimmed or anti-hijacked (still readable for ParentPoisonedMask).
    private static readonly HashSet<string> systemShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "DesktopMgr64.exe","DeskGo.exe","Codex.exe","explorer.exe","dwm.exe","ShellExperienceHost.exe","StartMenuExperienceHost.exe",
        "ApplicationFrameHost.exe","SearchHost.exe","SearchApp.exe","Taskmgr.exe","sihost.exe"
    };

    /// <summary>Explicit Win32 priority-class ordering. Never compare raw hex constants (IDLE 0x40 &gt; NORMAL 0x20!).</summary>
    internal static int PriorityRank(uint priorityClass) => priorityClass switch
    {
        0x40 => 0,    // IDLE_PRIORITY_CLASS
        0x4000 => 1,  // BELOW_NORMAL_PRIORITY_CLASS
        0x20 => 2,    // NORMAL_PRIORITY_CLASS
        0x8000 => 3,  // ABOVE_NORMAL_PRIORITY_CLASS
        0x80 => 4,    // HIGH_PRIORITY_CLASS
        0x100 => 5,   // REALTIME_PRIORITY_CLASS
        _ => -1
    };

    internal static bool Runtime(string name) => name.Equals("node.exe", ci) || name.Equals("python3.exe", ci) || Compiler(name);

    internal static bool Compiler(string name) => name.Equals("cl.exe", ci)
        || name.Equals("clang.exe", ci) || name.Equals("clang-cl.exe", ci) || name.Equals("clang++.exe", ci)
        || name.Equals("cc1.exe", ci) || name.Equals("cc1plus.exe", ci) || name.Equals("rustc.exe", ci)
        || name.Equals("gcc.exe", ci) || name.Equals("g++.exe", ci) || name.Equals("csc.exe", ci)
        || name.Equals("vbc.exe", ci) || name.Equals("ilc.exe", ci);

    // A collection of low-CPU interpreters may be unrelated work. Only dedicated
    // compiler leaves can share a sub-0.35-core contribution with their siblings.
    internal static bool CompilerLeaf(JobRecord row) => StrongCandidate(row) && Compiler(row.Name);

    // Exact matches for latency-sensitive helpers. Do not exclude unrelated compute tools
    // just because a path contains part of a helper's name.
    private static readonly HashSet<string> companionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Athena.exe", "AthenaProxy.exe", "wetype_server.exe", "WeType.exe",
        "WeTypeRenderer.exe", "WeTypeHelper.exe", "SteelSeriesGGEZ.exe", "SteelSeriesGG.exe",
        "ArmouryCrate.exe", "ArmouryCrate.UserSessionHelper.exe", "QQ.exe", "WeChat.exe",
        "Weixin.exe", "ChatGPT.exe", "ToDesk.exe", "obs32.exe", "YY.exe",
        "ffmpeg.exe", "ffplay.exe", "DaVinci Resolve.exe", "Resolve.exe", "Zoom.exe", "Teams.exe",
        "ollama.exe", "ollama app.exe", "llama-server.exe", "LM Studio.exe"
    };

    internal static bool NewlyExempt(string name) => companionNames.Contains(name) || SceneClassifier.IsPlayer(name) || IsShell(name) || IsCompanion(name)
        || name.Equals("OWNeacClient.exe", ci) || name.Equals("start_protected_game.exe", ci);

    internal static bool IsCompanion(string name)
    {
        if (companionNames.Contains(name)) return true;
        foreach (var part in companions) if (name.Contains(part, ci)) return true;
        return false;
    }

    internal static bool IsShell(string name) => systemShells.Contains(name);

    internal static bool Protected(string name) => IsAntiCheatOrSystem(name) || IsCompanion(name) || SceneClassifier.IsPlayer(name);

    internal static bool IsAntiCheatOrSystem(string name)
    {
        if (name.Equals("OWNeacClient.exe", ci) || name.Equals("start_protected_game.exe", ci)) return true;
        foreach (var part in antiCheatOrSystem) if (name.Contains(part, ci)) return true;
        return false;
    }

    /// <summary>
    /// Validates process creation identity AND liveness using GetExitCodeProcess == STILL_ACTIVE (259)
    /// (never undefined GetProcessTimes lpExitTime). When hasSync is true, also performs a 0-ms WAIT_TIMEOUT check
    /// so a literal exit code 259 cannot be mistaken for a live process.
    /// </summary>
    internal static bool Current(nint h, long birth, bool hasSync = false)
    {
        if (birth <= 0) return false;
        if (GetProcessTimes(h, out long created, out _, out _, out _) == 0 || created != birth) return false;
        if (GetExitCodeProcess(h, out uint exitCode) == 0 || exitCode != STILL_ACTIVE) return false;
        if (hasSync && WaitForSingleObject(h, 0) != WAIT_TIMEOUT) return false;
        return true;
    }

    internal static bool Gone(int pid, long birth, string expected)
    {
        nint h = OpenProcess(AccessReadOnly, 0, pid);
        if (h == 0) return Marshal.GetLastPInvokeError() == 87;
        try
        {
            if (GetProcessTimes(h, out long created, out _, out _, out _) == 0) return false;
            if (created != birth) return true;
            if (GetExitCodeProcess(h, out uint exitCode) == 0) return false;
            if (exitCode != STILL_ACTIVE) return true;
            char* buf = stackalloc char[1024];
            uint n = 1024;
            return QueryFullProcessImageNameW(h, 0, buf, ref n) != 0 && n <= 1024
                && !new ReadOnlySpan<char>(buf, (int)n).Equals(expected.AsSpan(), ci);
        }
        finally { CloseHandle(h); }
    }

    internal static string ReadPath(int pid, long birth)
    {
        nint h = OpenProcess(AccessReadOnly, 0, pid);
        if (h == 0) return "";
        try
        {
            if (!Current(h, birth)) return "";
            char* path = stackalloc char[1024];
            uint n = 1024;
            return QueryFullProcessImageNameW(h, 0, path, ref n) == 0 || n < 4 || n > 1024 ? "" : new string(path, 0, (int)n);
        }
        finally { CloseHandle(h); }
    }

    internal static bool ReadCreationTime(int pid, out long birth)
    {
        birth = 0;
        if (pid <= 0) return false;
        nint h = OpenProcess(AccessReadOnly, 0, pid);
        if (h == 0) return false;
        try
        {
            if (GetProcessTimes(h, out long created, out _, out _, out _) == 0 || created <= 0) return false;
            if (GetExitCodeProcess(h, out uint exitCode) == 0 || exitCode != STILL_ACTIVE) return false;
            birth = created;
            return true;
        }
        finally { CloseHandle(h); }
    }

    private static bool SameUser(nint handle)
    {
        if (OpenProcessToken(-1, 8, out nint self) == 0) return false;
        try
        {
            if (OpenProcessToken(handle, 8, out nint other) == 0) return false;
            try
            {
                byte* a = stackalloc byte[128];
                byte* b = stackalloc byte[128];
                if (GetTokenInformation(self, 1, a, 128, out _) == 0 || GetTokenInformation(other, 1, b, 128, out _) == 0) return false;
                return EqualSid(*(nint*)a, *(nint*)b) != 0;
            }
            finally { CloseHandle(other); }
        }
        finally { CloseHandle(self); }
    }

    /// <summary>Check identity, original path, session and user on the same handle used to inspect, mutate, or restore.</summary>
    internal static bool SameWorker(nint handle, int pid, long birth, string expected, bool hasSync = false)
    {
        if (pid <= 0 || pid == Environment.ProcessId || !Current(handle, birth, hasSync)
            || ProcessIdToSessionId(pid, out uint session) == 0 || session == 0
            || ProcessIdToSessionId(Environment.ProcessId, out uint current) == 0 || current != session
            || !SameUser(handle)) return false;
        char* path = stackalloc char[1024];
        uint n = 1024;
        return QueryFullProcessImageNameW(handle, 0, path, ref n) != 0 && n == expected.Length
            && new ReadOnlySpan<char>(path, (int)n).Equals(expected.AsSpan(), ci);
    }

    /// <summary>
    /// Mandatory two-stage open: acquire read-only 0x1000 probe handle first, validate identity,
    /// keep probe open until the minimal-mask mutation handle is opened, then re-validate on the mutation handle.
    /// </summary>
    internal static JobResult OpenVerified(int pid, long birth, string expectedPath, uint mutationRights, out nint handle)
    {
        handle = 0;
        if (pid <= 0 || pid == Environment.ProcessId || birth <= 0 || expectedPath.Length is < 4 or > 1024)
            return JobResult.Gone;
        string name = Path.GetFileName(expectedPath);
        if (Protected(name) || SceneClassifier.Game(name) || SceneClassifier.Guarded(name) ||
            (IsShell(name) && (mutationRights & ~AccessReadQuery) != 0))
            return JobResult.Manual;

        bool writing = (mutationRights & ~AccessReadQuery) != 0;
        if (writing)
        {
            nint probe = OpenProcess(AccessReadOnly, 0, pid);
            if (probe == 0) return Marshal.GetLastPInvokeError() == 87 ? JobResult.Gone : JobResult.Retry;
            try
            {
                if (!SameWorker(probe, pid, birth, expectedPath))
                    return Gone(pid, birth, expectedPath) ? JobResult.Gone : JobResult.Retry;
                nint h = OpenProcess(mutationRights, 0, pid);
                if (h == 0) return Marshal.GetLastPInvokeError() == 87 ? JobResult.Gone : JobResult.Retry;
                bool hasSync = (mutationRights & AccessSynchronize) != 0;
                if (!SameWorker(h, pid, birth, expectedPath, hasSync))
                {
                    CloseHandle(h);
                    return Gone(pid, birth, expectedPath) ? JobResult.Gone : JobResult.Retry;
                }
                handle = h;
                return JobResult.Ok;
            }
            finally { CloseHandle(probe); }
        }
        else
        {
            nint h = OpenProcess(mutationRights, 0, pid);
            if (h == 0) return Marshal.GetLastPInvokeError() == 87 || Gone(pid, birth, expectedPath)
                ? JobResult.Gone : JobResult.Retry;
            if (!SameWorker(h, pid, birth, expectedPath, (mutationRights & AccessSynchronize) != 0))
            {
                CloseHandle(h);
                return Gone(pid, birth, expectedPath) ? JobResult.Gone : JobResult.Retry;
            }
            handle = h;
            return JobResult.Ok;
        }
    }

    // Only an otherwise eligible candidate gets this read-only role probe. Check the
    // launch role in a bounded stack buffer; do not store or log command lines.
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int key, void* data, uint bytes, out uint returned);

    internal static bool RendererRole(ReadOnlySpan<char> arguments) =>
        arguments.Contains("gpu-process", ci) ||
        arguments.Contains("--type", ci) && (arguments.Contains("renderer", ci)
            || arguments.Contains("utility", ci) || arguments.Contains("zygote", ci))
        || arguments.Contains("--utility-sub-type=", ci)
        || arguments.Contains("-contentproc", ci) || arguments.Contains("nvenc", ci);

    internal static bool NonRenderer(int id, long birth, string path)
    {
        if (nint.Size != 8 || OpenVerified(id, birth, path, AccessReadOnly, out nint h) != JobResult.Ok) return false;
        const int capacity = 8192;
        byte* data = stackalloc byte[capacity];
        try
        {
            if (NtQueryInformationProcess(h, 60, data, capacity, out uint used) != 0 || used is <= 16 or > capacity)
                return false;
            ushort length = *(ushort*)data;
            byte* start = *(byte**)(data + 8);
            if (length == 0 || (length & 1) != 0 || length > used - 16 || start < data + 16 || start > data + used - length)
                return false;
            return !RendererRole(new ReadOnlySpan<char>(start, length / 2));
        }
        finally
        {
            new Span<byte>(data, capacity).Clear();
            CloseHandle(h);
        }
    }

    // Admission is based on observed behaviour and identity, not a user's compiler install folder.
    // Unknown paths can receive a reversible CPU hint only, never CPU sets or a Job cap.
    internal static bool AllowedImage(string path)
    {
        if (path.Length is < 7 or > 1024 || !Path.IsPathFullyQualified(path) ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            !path.EndsWith(".exe", ci) || path.Contains("..", StringComparison.Ordinal) ||
            path.StartsWith(windows, ci) || path.StartsWith(systemApps, ci) ||
            SceneClassifier.InGameLibrary(path)) return false;
        string name = Path.GetFileName(path);
        return !Protected(name) && !IsShell(name) && !SceneClassifier.Game(name)
            && !SceneClassifier.Guarded(name) && !SceneClassifier.IsDesktopUiTool(name)
            && !SceneClassifier.IsLauncher(name);
    }

    internal static bool StrongCandidate(JobRecord row) =>
        row.SchedulableName && !row.HasChildren && !row.Visible && !row.MediaProtected && !row.RecentForeground && !row.RecentFamily
        && !row.Protected && row.HasValidCpuDelta && row.HardFaultsPerSec is >= 0 and < 10;

    internal static bool Exempt(string exe, string[] list)
    {
        foreach (var entry in list) if (exe.Equals(entry, ci)) return true;
        return false;
    }

    internal static bool Exempt(JobRecord row, string[] list, HashSet<(int Pid, long Birth)>? sessionExempt = null)
    {
        if (Exempt(row.Name, list)) return true;
        return sessionExempt != null && sessionExempt.Contains((row.Id, row.Birth));
    }

    /// <summary>
    /// Central disposition check for all AetherBrain layers. Enforces strict hands-off on
    /// anti-cheat, games, system processes, audio/voice/proxy companions, self, and owned children.
    /// </summary>
    internal static MutationDisposition CheckMutation(
        JobRecord row,
        ProcessBook book,
        int foreground,
        string[] whitelist,
        MutationPurpose purpose,
        SeqLockBus? bus = null,
        HashSet<(int Pid, long Birth)>? sessionExempt = null)
    {
        return BackgroundSafety(row, book, foreground, whitelist, purpose, bus, sessionExempt, false);
    }

    // A hard fault ends a lease. To count a rebound, every other ownership and
    // activity check must still pass. This read-only path never permits a write.
    internal static bool ReboundObservable(JobRecord row, ProcessBook book, int foreground,
        string[] whitelist, HashSet<(int Pid, long Birth)> sessionExempt) =>
        row.HardFaultsPerSec >= 3 && BackgroundSafety(row, book, foreground, whitelist,
            MutationPurpose.MemoryShield, book.Bus, sessionExempt, true) == MutationDisposition.Allowed;

    private static MutationDisposition BackgroundSafety(JobRecord row, ProcessBook book,
        int foreground, string[] whitelist, MutationPurpose purpose, SeqLockBus? bus,
        HashSet<(int Pid, long Birth)>? sessionExempt, bool observingFault)
    {
        if (row.Id <= 0 || row.Id == Environment.ProcessId) return MutationDisposition.DenySelfOrChild;
        if (bus != null && bus.IsOwnedChild(row.Id, row.Birth)) return MutationDisposition.DenySelfOrChild;
        if (IsAntiCheatOrSystem(row.Name) || IsShell(row.Name) || row.GameGuard) return MutationDisposition.DenyProtected;
        if (row.Player || row.IsCompanion || row.MediaProtected) return MutationDisposition.DenyCompanion;
        if (row.IsGame || row.LibraryGame || row.BehavioralGame) return MutationDisposition.DenyGame;
        if (Exempt(row, whitelist, sessionExempt)) return MutationDisposition.DenyExempt;
        if (!book.ActivityCurrent || !book.All.TryGetValue(row.Id, out var present) || present.Birth != row.Birth)
            return MutationDisposition.DenyNotProven;

        if (purpose == MutationPurpose.QosHeal)
        {
            if (row.Id != foreground || foreground <= 0) return MutationDisposition.DenyForeground;
        }
        else
        {
            // Recent foregrounds and ordinary visible windows are always left alone, including cold decoders.
            if (row.RecentForeground || row.RecentFamily || row.Visible || foreground <= 0 || row.Id == foreground
                || book.IsAncestor(row, foreground) || !book.All.TryGetValue(foreground, out var fgRow)
                || book.IsAncestor(fgRow, row.Id))
                return MutationDisposition.DenyForeground;
            if (!row.HasValidCpuDelta || !double.IsFinite(row.Cores)) return MutationDisposition.DenyNotProven;
            if (purpose is MutationPurpose.Packing or MutationPurpose.AntiHijack && !row.SchedulableName && !row.HeavyBackground)
                return MutationDisposition.DenyNotProven;
            if (purpose is MutationPurpose.JobGovernor or MutationPurpose.Spillover && !StrongCandidate(row))
                return MutationDisposition.DenyNotProven;
            if (purpose == MutationPurpose.MemoryShield && (row.HasChildren || !observingFault && row.HardFaultsPerSec != 0))
                return MutationDisposition.DenyNotProven;
        }

        // Protect render/voice subtrees even when the decoder's executable has an unrelated name.
        if (!book.TryParent(row, out var parent)) return MutationDisposition.DenyNotProven;
        for (int depth = 0; ; depth++)
        {
            if (depth >= 48 || parent.Id == Environment.ProcessId || parent.Id == foreground ||
                parent.LibraryGame || parent.BehavioralGame || parent.MediaProtected || Exempt(parent, whitelist, sessionExempt))
                return MutationDisposition.DenyTreeConflict;
            if (purpose != MutationPurpose.QosHeal && !parent.Name.Equals("explorer.exe", ci) &&
                (parent.RecentForeground || parent.RecentFamily)) return MutationDisposition.DenyTreeConflict;
            if (IsShell(parent.Name)) break;
            if (parent.Protected || (bus != null && bus.IsOwnedChild(parent.Id, parent.Birth)))
                return MutationDisposition.DenyTreeConflict;
            if (!book.TryParent(parent, out var next)) break;
            parent = next;
        }
        string path = row.ImagePath();
        if (!AllowedImage(path) || !Path.GetFileName(path.AsSpan()).Equals(row.Name, ci))
            return MutationDisposition.DenyIdentityMismatch;
        if (book.Learning?.IsProtected(row.ImageKey) == true) return MutationDisposition.DenyExempt;
        if (!row.VerifiedNonRenderer) return MutationDisposition.DenyNotProven;
        return MutationDisposition.Allowed;
    }
}

// Per parent instance and executable. A worker is represented by its ProcessBook
// object, replaced on PID reuse. Never carry one process's time forward to another.
// Nine observations cover 3.6 s even at the minimum 500 ms policy interval.
internal sealed class BatchEvidence
{
    private sealed class Observation
    {
        internal FrameStamp Stamp;
        internal readonly Dictionary<JobRecord, (double Cores, bool Compiler)> Loads = new(8);
    }
    private readonly Observation?[] history = new Observation[9];
    private readonly List<JobRecord> normal = new(8), compilers = new(8);
    private int next, count;
    internal int CoveredMs { get; private set; }
    internal bool HasLoad { get; private set; }
    internal bool Ready { get; private set; }
    internal bool Shared { get; private set; }
    internal List<JobRecord> Qualified => Shared ? compilers : normal;
    private int qualifyingDepth;

    // When three 0.34-core leaves rise to 0.35 each, the per-process
    // score may still be too low. Keep the same conservative shared route
    // available across that boundary, but prefer the ordinary one if viable.
    internal bool TryShared()
    {
        if (!Ready || Shared || compilers.Count < 3 || !Supported(compilers, qualifyingDepth)) return false;
        Shared = true;
        return true;
    }

    private Observation At(int back) => history[(next + history.Length - 1 - back) % history.Length]!;

    // The same surviving members must jointly clear the floor at every observation.
    // Testing only the end points lets an unrelated short task fill a hole in between.
    private bool Supported(List<JobRecord> members, int depth)
    {
        if (members.Count == 0) return false;
        for (int i = 0; i <= depth; i++)
        {
            double sum = 0;
            var evidence = At(i).Loads;
            foreach (var row in members) sum += evidence[row].Cores;
            if (!WorkerBatches.AtFloor(sum)) return false;
        }
        return true;
    }

    private static void Intersect(List<JobRecord> members, Observation entry, bool shared)
    {
        for (int k = members.Count - 1; k >= 0; k--)
        {
            if (!entry.Loads.TryGetValue(members[k], out var load) ||
                (shared ? !load.Compiler || load.Cores < .10 : load.Cores < .35))
                members.RemoveAt(k);
        }
    }

    internal void Record(List<JobRecord> members, in FrameStamp stamp, in SustainedPressure pressure, bool allowShared)
    {
        // The foreground can remain busy while the scheduler is restoring a lease.
        // Time spent without an actual candidate scan cannot count toward a new one.
        if (count > 0 && stamp.ObservedMs - At(0).Stamp.ObservedMs is < 500 or > 1800)
            count = next = 0;
        var current = history[next] ??= new Observation();
        current.Stamp = stamp;
        current.Loads.Clear();
        foreach (var row in members)
            if (row.HasValidCpuDelta && double.IsFinite(row.Cores) && row.Cores >= .10)
                current.Loads[row] = (row.Cores, allowShared && JobSafety.CompilerLeaf(row));
        next = (next + 1) % history.Length;
        count = Math.Min(history.Length, count + 1);
        normal.Clear();
        normal.AddRange(members);
        compilers.Clear();
        if (allowShared) compilers.AddRange(members);
        HasLoad = Ready = Shared = false;
        CoveredMs = 0;
        if (pressure.RequiredMs == 0) return;
        for (int i = 0; i < count; i++)
        {
            var prior = At(i);
            if (prior.Stamp.ObservedMs < pressure.StartedAt) break;
            Intersect(normal, prior, false);
            Intersect(compilers, prior, true);
            bool ordinary = Supported(normal, i);
            if (!ordinary && !(compilers.Count >= 3 && Supported(compilers, i))) break;
            HasLoad = true;
            CoveredMs = pressure.CoveredMs(prior.Stamp);
            if (!pressure.Ready || CoveredMs < pressure.RequiredMs) continue;
            Shared = !ordinary;
            qualifyingDepth = i;
            Ready = true;
            break;
        }
    }
}

// A hint can itself cause the CPU drop. Releasing and instantly readmitting
// the very same workers would create an oscillation. Keep this state only
// on the affected process instances and only for the same foreground epoch.
internal sealed class AdjustmentPause
{
    private long released;
    private ulong foreground;
    private int seconds;

    internal bool LostComparison { get; private set; }
    internal int Start(ulong epoch, long now, bool lostComparison)
    {
        if (foreground != epoch || now < released || now - released >= 600000) seconds = 0;
        seconds = seconds switch { 0 => 30, 30 => 90, _ => 300 };
        released = now;
        foreground = epoch;
        LostComparison = lostComparison;
        return seconds;
    }

    internal bool Waiting(ulong epoch, long now) => foreground == epoch && now >= released && now - released < seconds * 1000L;
}

internal sealed class WorkerBatches
{
    private sealed class Group
    {
        internal readonly List<JobRecord> Members = new(8);
        internal readonly BatchEvidence Proof = new();
    }
    private readonly record struct Key(int Parent, long Birth, string Path);
    private readonly Dictionary<Key, Group> groups = new();
    private readonly List<Key> expired = new();
    internal readonly List<JobRecord> Candidates = new(32);
    internal double Load { get; private set; }
    internal double Risk { get; private set; }
    internal bool Shared { get; private set; }
    internal bool HasLoad { get; private set; }
    internal string GuardReason { get; private set; } = "";
    private double guardedLoad;
    internal bool Delayed { get; private set; }
    internal bool Oversized { get; private set; }
    internal string RestReason { get; private set; } = "";
    internal int CoveredMs { get; private set; }

    // Summing eight 0.1-core leaves otherwise rounds to just below the floor.
    internal static bool AtFloor(double load) => double.IsFinite(load) && load >= .8 - 1e-12;

    internal static double Score(double totalRisk, double load, int workers)
        => workers < 1 || !AtFloor(load) || !double.IsFinite(load + totalRisk) ? 0 :
           Math.Clamp(.65 * (totalRisk / workers) + .35 * Math.Min(1, load / 3.0), 0, 1);

    internal static (double Score, double Load) Rate(BatchEvidence proof, Sample s, bool allowShared)
    {
        double phi = LearningWindow.HasTiming(s) ? s.PhiStutter : 0;
        double load = 0, risk = 0;
        if (!proof.Shared)
        {
            foreach (var row in proof.Qualified)
            {
                load += row.Cores;
                risk += HybridJobScheduler.ComputeUtilityRisk(row.Cores, s.GameForeground, phi, true);
            }
            double score = Score(risk, load, proof.Qualified.Count);
            if (!allowShared || HybridJobScheduler.PermitBatch(s, score, ThermalStage.Normal, false) || !proof.TryShared())
                return (score, load);
        }
        load = 0;
        foreach (var row in proof.Qualified) load += row.Cores;
        return (Score(HybridJobScheduler.ComputeUtilityRisk(load, s.GameForeground, phi, true), load, 1), load);
    }

    private void ResetSelection()
    {
        Candidates.Clear();
        Load = Risk = guardedLoad = CoveredMs = 0;
        GuardReason = RestReason = "";
        Shared = HasLoad = Delayed = Oversized = false;
    }

    internal void Clear() { groups.Clear(); ResetSelection(); }

    // Report one concrete blocker for the busiest known worker, without
    // repeating the identity or activity probe merely to populate the UI.
    private void Guard(JobRecord row, MutationDisposition why)
    {
        if ((!row.Worker && !row.HeavyBackground) || row.Cores <= guardedLoad) return;
        guardedLoad = row.Cores;
        GuardReason = why switch
        {
            MutationDisposition.DenyCompanion => "任务涉及音视频或 GPU 活动，暂不调整",
            MutationDisposition.DenyForeground => "任务有可见窗口，或与近期前台有关",
            MutationDisposition.DenyExempt => "后台任务已豁免或仍在保护期",
            MutationDisposition.DenyTreeConflict => "同组进程受保护，或父子关系无法核实",
            MutationDisposition.DenyIdentityMismatch => "任务路径不适用或与进程名不符",
            MutationDisposition.DenyNotProven => "未能确认任务角色或进程归属",
            MutationDisposition.DenyRetryDelay => "上次核验未通过，稍后再查进程设置",
            MutationDisposition.DenyLeafConditions => "任务仍有子进程，或硬缺页读数不合适",
            _ => "后台任务受保护，保留当前设置"
        };
    }

    internal void Find(ProcessBook book, Sample s, string[] whitelist, long now,
        in SustainedPressure pressure, in ContextIdentity context, bool allowShared,
        HashSet<(int Pid, long Birth)>? sessionExempt = null, Predicate<JobRecord>? excluded = null)
    {
        if (!book.Ready || !book.ForegroundKnown || s.Locked || pressure.RequiredMs == 0) { Clear(); return; }
        foreach (var group in groups.Values) group.Members.Clear();
        expired.Clear();
        ResetSelection();
        foreach (var row in book.All.Values)
        {
            if (row.Id == s.ForegroundPid || row.HighPrioritySinceMs >= 0 ||
                !row.HasValidCpuDelta || !double.IsFinite(row.Cores) || row.Cores < .10)
                continue;
            if (row.Cores < .35)
            {
                if (!allowShared || !JobSafety.Compiler(row.Name)) continue;
                if (!JobSafety.StrongCandidate(row))
                {
                    Guard(row, row.MediaProtected ? MutationDisposition.DenyCompanion :
                        row.Visible || row.RecentForeground || row.RecentFamily ? MutationDisposition.DenyForeground :
                        MutationDisposition.DenyLeafConditions);
                    continue;
                }
            }
            var status = now < row.RetryPackingAfter ? MutationDisposition.DenyRetryDelay :
                excluded?.Invoke(row) == true ? MutationDisposition.DenyQuarantined :
                JobSafety.CheckMutation(row, book, s.ForegroundPid, whitelist, MutationPurpose.Packing, book.Bus, sessionExempt);
            if (status != MutationDisposition.Allowed || !book.TryParent(row, out var parent))
            {
                Guard(row, status);
                continue;
            }
            if (allowShared && row.RetryAfterRelease is { } pause && pause.Waiting(context.Epoch, now))
            {
                RestReason = pause.LostComparison ? "上次比较未能完成，暂不重复调整这组任务" :
                    "这组任务的负载刚回落，暂不重复调整";
                continue;
            }
            string path = row.ImagePath();
            var key = new Key(parent.Id, parent.Birth, path);
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new Group();
            group.Members.Add(row);
        }
        var stamp = new FrameStamp(s, now);
        foreach (var pair in groups)
        {
            Group group = pair.Value;
            if (group.Members.Count == 0) { expired.Add(pair.Key); continue; }
            var proof = group.Proof;
            proof.Record(group.Members, stamp, pressure, allowShared);
            if (!proof.Ready)
            {
                HasLoad |= proof.HasLoad;
                CoveredMs = Math.Max(CoveredMs, proof.CoveredMs);
                continue;
            }
            var (score, load) = Rate(proof, s, allowShared);
            var members = proof.Qualified;
            // Transactions must cover every qualified member. Never split a
            // group at the journal boundary or let one block a smaller group.
            if (members.Count > LeaseStore.Limit) { Oversized = true; continue; }
            if (score < Risk || score == Risk && load <= Load) continue;
            // A deferred high-load group must not starve an independent candidate.
            if (allowShared && book.Learning?.Delayed(members[0].ImageKey, context,
                DecisionContext.From(s, load), LearningAction.Yield, now) == true)
            { Delayed = true; continue; }
            Risk = score;
            Load = load;
            Shared = proof.Shared;
            Candidates.Clear();
            Candidates.AddRange(members);
        }
        foreach (var key in expired) groups.Remove(key);
        if (Candidates.Count > 0) s.Target = Candidates[0].Name;
    }
}
