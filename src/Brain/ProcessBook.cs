#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Single reusable SystemProcessInformation buffer.
/// Live-verified x64 offsets: WorkingSetSize = 144 (0x90), PrivatePageCount = 200 (0xC8).
/// Detects competing controllers (PerformanceBar.exe, Local\PulseDesktop2 mutex, other Pulse*.exe)
/// while excluding Pulse's own HUD, studio and keeper children via SeqLockBus.
/// </summary>
internal sealed unsafe class ProcessBook : IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 248)]
    private struct NativeProcess
    {
        [FieldOffset(0)] public uint Next;
        [FieldOffset(8)] public long ResidentPrivate;
        // x64 SystemProcessInformation.HardFaultCount (Win7+), distinct from total soft + hard page faults.
        [FieldOffset(16)] public uint HardFaults;
        [FieldOffset(32)] public long Birth;
        [FieldOffset(40)] public long User;
        [FieldOffset(48)] public long Kernel;
        [FieldOffset(56)] public ushort NameBytes;
        [FieldOffset(64)] public char* Name;
        [FieldOffset(80)] public nint Id;
        [FieldOffset(88)] public nint Parent;
        [FieldOffset(96)] public uint Handles;
        [FieldOffset(100)] public uint Session;
        [FieldOffset(128)] public uint Faults;
        [FieldOffset(144)] public nuint WorkingSetBytes; // Confirmed x64 WorkingSetSize (0x90) — NOT 176!
        [FieldOffset(200)] public long PrivateBytes;     // PrivatePageCount (0xC8)
        [FieldOffset(232)] public long ReadBytes;
        [FieldOffset(240)] public long WrittenBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionQuery { internal uint Session, Capacity; internal byte* Buffer; }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int kind, void* buffer, uint length, out uint required);
    [DllImport("kernel32.dll")] private static extern int ProcessIdToSessionId(int pid, out uint session);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint OpenMutexW(uint access, int inherit, string name);

    internal readonly Dictionary<int, JobRecord> All = new(512);
    private readonly (int Pid, long Birth, long At)[] pendingFocus = new (int, long, long)[64];
    private int pendingFocusCount;
    private readonly List<int> expired = new(64);
    private readonly uint session;
    private byte* buffer;
    private uint capacity;
    private bool entireMachine;
    private long pass, lastTick = -1;
    internal long Pass => pass;
    internal bool ActivityCurrent { get; private set; }
    private readonly PressureWatch growth = new();
    internal SeqLockBus? Bus;
    internal AdaptivePolicy? Learning;
    internal string Channel = "";
    internal bool LegacyRunning { get; private set; }
    internal bool CompetingPulse { get; private set; }
    internal bool ForegroundKnown { get; private set; }
    internal bool Ready { get; private set; }
    internal string RunningGame { get; private set; } = "";
    internal int RunningGameId { get; private set; }

    internal ProcessBook()
    {
        if (ProcessIdToSessionId(Environment.ProcessId, out uint here) != 0) session = here;
    }

    public void Dispose()
    {
        NativeMemory.Free(buffer);
        buffer = null;
        capacity = 0;
    }

    internal bool CheckPulse2Mutex()
    {
        nint h = OpenMutexW(JobSafety.AccessSynchronize, 0, @"Local\PulseDesktop2" + Channel);
        // An access-denied result is not proof that no competing controller owns the mutex.
        if (h == 0) return Marshal.GetLastPInvokeError() == 5;
        JobSafety.CloseHandle(h);
        return true;
    }

    private bool Read(out uint size)
    {
        size = 0;
        if (session == 0 || nint.Size != 8) return false;
        for (int retry = 0; retry < 6; retry++)
        {
            int status;
            if (!entireMachine)
            {
                SessionQuery request = new() { Session = session, Capacity = capacity, Buffer = buffer };
                status = NtQuerySystemInformation(53, &request, (uint)sizeof(SessionQuery), out size);
                if (status != unchecked((int)0xc0000004) && (status != 0 || size < sizeof(NativeProcess) || size > capacity))
                {
                    entireMachine = true;
                    continue;
                }
            }
            else status = NtQuerySystemInformation(5, buffer, capacity, out size);
            if (status == 0) return size >= sizeof(NativeProcess) && size <= capacity;
            if (status != unchecked((int)0xC0000004) || size > 16 * 1024 * 1024) return false;
            uint need = Math.Max(size + 128 * 1024, capacity + 128 * 1024);
            if (need > 16 * 1024 * 1024) return false;
            buffer = (byte*)NativeMemory.Realloc(buffer, need);
            capacity = need;
        }
        return false;
    }

    internal static bool ComparableCpu(long lastPass, long currentPass, double divisor, long previous, long value) =>
        lastPass > 0 && lastPass == currentPass - 1 && divisor > 0 && value >= previous;

    internal bool Update(Sample s, long now, bool checkGameLibraries = false)
    {
        Ready = ForegroundKnown = LegacyRunning = CompetingPulse = false;
        RunningGame = s.TopCpu = s.Target = s.GrowthTop = "";
        RunningGameId = s.Workers = 0;
        s.Charges = null;
        s.WorkerCores = s.WorkerMiB = s.TopCpuPct = double.NaN;
        if (CheckPulse2Mutex()) CompetingPulse = true;
        if (!Read(out uint size)) return false;
        ++pass;
        long elapsed = lastTick >= 0 ? now - lastTick : 0;
        bool hasValidDelta = elapsed is >= 100 and <= 30000;
        double divisor = hasValidDelta ? elapsed * 10000d : 0;
        bool found = false;
        for (uint offset = 0; ;)
        {
            if (size - offset < sizeof(NativeProcess)) return false;
            var p = (NativeProcess*)(buffer + offset);
            uint span = p->Next == 0 ? size - offset : p->Next;
            if (span < sizeof(NativeProcess) || span > size - offset) return false;
            if (p->Session == session && p->Id > 0 && p->Id <= int.MaxValue && p->Birth > 0
                && p->NameBytes > 0 && p->NameBytes <= 1024 && (p->NameBytes & 1) == 0)
            {
                if ((byte*)p->Name < buffer || (byte*)p->Name > buffer + size - p->NameBytes) return false;
                int id = (int)p->Id;
                if (id == Environment.ProcessId) found = true;
                if (!All.TryGetValue(id, out JobRecord? row) || row.Birth != p->Birth)
                {
                    row = new JobRecord(id, p->Birth, new string(p->Name, 0, p->NameBytes / 2));
                    All[id] = row;
                }
                row.Parent = (int)p->Parent;
                row.HandleCount = (int)p->Handles;
                row.WorkingSetBytes = p->WorkingSetBytes > long.MaxValue ? long.MaxValue : (long)p->WorkingSetBytes;
                row.PrivateBytes = Math.Max(0, p->PrivateBytes);
                long resident = p->ResidentPrivate >= 0 && p->ResidentPrivate <= row.WorkingSetBytes &&
                    (p->ResidentPrivate & 4095) == 0 ? p->ResidentPrivate : -1;
                row.HasChildren = false;
                long cpu = p->User + p->Kernel;
                bool hadDelta = ComparableCpu(row.Pass, pass, divisor, row.CpuTicks, cpu);
                row.HasValidCpuDelta = hadDelta;
                row.Cores = hadDelta ? Math.Min(Environment.ProcessorCount, (cpu - row.CpuTicks) / divisor) : 0;
                row.HardFaultsPerSec = HardFaultRate(row.HardFaults, p->HardFaults, elapsed, hadDelta);
                row.HardFaults = p->HardFaults;
                row.CpuTicks = cpu;
                row.Pass = pass;
                if (id == s.ForegroundPid) row.LastForeground = now;
                if (!hadDelta || row.Cores < .8 || id == s.ForegroundPid || elapsed > 6500) row.BusySince = -1;
                else if (row.BusySince < 0) row.BusySince = now;

                // The same snapshot supplies private RAM, paging and transfer counters.
                // No process handles, command line or per-page probe on this path.
                row.ObserveMemory(now, elapsed, resident, p->ReadBytes, p->WrittenBytes, p->Faults, id == s.ForegroundPid);

                // Reset Anti-Hijack dwell timer when process drops below 0.5 cores, loses CPU delta, or enters foreground.
                if (!hadDelta || row.Cores < 0.5 || id == s.ForegroundPid)
                    row.HighPrioritySinceMs = -1;

                if (row.Name.Equals("PerformanceBar.exe", StringComparison.OrdinalIgnoreCase))
                    LegacyRunning = true;
                if (id != Environment.ProcessId
                    && (row.Name.Equals("Pulse.exe", StringComparison.OrdinalIgnoreCase)
                        || row.Name.Equals("Pulse2.exe", StringComparison.OrdinalIgnoreCase)
                        || row.Name.Equals("Pulse3.exe", StringComparison.OrdinalIgnoreCase)
                        || row.Name.Equals("Pulse4.exe", StringComparison.OrdinalIgnoreCase)
                        || row.Name.Equals("Pulse.Daemon.exe", StringComparison.OrdinalIgnoreCase)))
                {
                    bool ownChild = Bus != null && Bus.IsOwnedChild(id, p->Birth);
                    if (!ownChild) CompetingPulse = true;
                }
                if (checkGameLibraries && !row.Protected && !row.CheckedLibrary && !row.Worker)
                {
                    string image = row.ImagePath();
                    if (image.Length > 0)
                    {
                        row.CheckedLibrary = true;
                        if (SceneClassifier.InGameLibrary(image) && !SceneClassifier.IsLauncher(row.Name))
                            row.LibraryGame = true;
                    }
                }
                if (row.IsGame || row.GameGuard || (row.LibraryGame && RunningGameId == 0))
                {
                    RunningGame = row.Name;
                    RunningGameId = row.Id;
                }
            }
            if (p->Next == 0) break;
            offset += p->Next;
        }
        if (!found) { entireMachine = true; return false; }
        expired.Clear();
        foreach (JobRecord row in All.Values) if (row.Pass != pass) expired.Add(row.Id);
        foreach (int pid in expired) All.Remove(pid);
        foreach (JobRecord row in All.Values)
        {
            if (!TryParent(row, out var parent)) continue;
            if (row.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)
                && (parent.Worker || TryParent(parent, out var grand) && grand.IsPython)
                && row.ImagePath().Equals(ConsoleHost, StringComparison.OrdinalIgnoreCase)) continue;
            parent.HasChildren = true;
        }

        RefreshActivity(s, now);
        double occupied = 0, peak = 0;
        long memory = 0;
        foreach (JobRecord row in All.Values)
        {
            if (row.Id == s.ForegroundPid) { ForegroundKnown = true; continue; }
            if (row.Id == Environment.ProcessId) continue;
            if (row.Cores > peak)
            {
                peak = row.Cores;
                s.TopCpu = row.Name;
            }
            if (row.Protected || row.MediaProtected || row.Visible || (!row.Worker && !row.HeavyBackground)) continue;
            if (row.Cores >= 0.03)
            {
                s.Workers++;
                occupied += row.Cores;
                memory += row.PrivateBytes;
            }
        }
        lastTick = now;
        if (divisor > 0)
        {
            s.WorkerCores = occupied;
            s.WorkerMiB = memory / 1048576d;
            if (peak > 0) s.TopCpuPct = peak * 100 / Environment.ProcessorCount;
        }
        growth.Update(s, now, All);
        int studio = 0;
        Bus?.GetStudioChild(out studio, out _);
        s.Charges = growth.Inspect(now, All, ForegroundKnown ? s.ForegroundPid : 0, studio > 0 && !s.Locked);
        return Ready = true;
    }

    internal static double HardFaultRate(uint previous, uint current, long elapsed, bool comparable)
    {
        if (!comparable || current < previous || elapsed is < 100 or > 30000) return double.NaN;
        double rate = (current - previous) * 1000d / elapsed;
        return rate <= 1_000_000 ? rate : double.NaN;
    }

    internal void ObserveForeground(int pid, long birth, long now)
    {
        if (pid <= 0 || birth <= 0) return;
        if (All.TryGetValue(pid, out var row) && row.Birth == birth)
        {
            row.LastForeground = now;
            row.RecentForeground = true;
            row.ColdSinceMs = row.BusySince = -1;
            return;
        }
        // The hook can see a newly launched app before the next 1 Hz process list. Remember
        // the verified identity even if the user switches away before that scan.
        int oldest = 0;
        for (int i = 0; i < pendingFocusCount; i++)
        {
            if (pendingFocus[i].Pid == pid) { pendingFocus[i] = (pid, birth, now); return; }
            if (pendingFocus[i].At < pendingFocus[oldest].At) oldest = i;
        }
        int slot = pendingFocusCount < pendingFocus.Length ? pendingFocusCount++ : oldest;
        pendingFocus[slot] = (pid, birth, now);
    }

    // Update revocation signals even between full process scans. New activity takes effect
    // immediately; a brief gap in audio/decode attribution cannot make a renderer eligible.
    internal void RefreshActivity(Sample s, long now)
    {
        ActivityCurrent = s.ActivityFresh(now);
        for (int i = pendingFocusCount - 1; i >= 0; i--)
        {
            var focus = pendingFocus[i];
            if (now - focus.At is >= 0 and < 90000)
            {
                if (!All.TryGetValue(focus.Pid, out var owner) || owner.Birth != focus.Birth) continue;
                owner.LastForeground = Math.Max(owner.LastForeground, focus.At);
            }
            pendingFocus[i] = pendingFocus[--pendingFocusCount];
        }
        if (All.TryGetValue(s.ForegroundPid, out var current)) current.LastForeground = now;
        // Propagate focus to the non-shell parent chain. This also protects sibling workers
        // of a focused child UI, without treating every program launched by Explorer as one app.
        foreach (var row in All.Values)
        {
            if (row.LastForeground <= row.ForwardedFocus) continue;
            row.ForwardedFocus = row.LastForeground;
            var child = row;
            for (int depth = 0; depth < 48 && TryParent(child, out var parent); depth++)
            {
                if (JobSafety.IsShell(parent.Name)) break;
                parent.FamilyFocus = Math.Max(parent.FamilyFocus, row.LastForeground);
                child = parent;
            }
        }
        foreach (var row in All.Values)
        {
            int id = row.Id;
            row.RecentForeground = row.LastForeground >= 0 && now - row.LastForeground is >= 0 and < 90000;
            row.RecentFamily = row.FamilyFocus >= 0 && now - row.FamilyFocus is >= 0 and < 90000;
            row.Visible = Array.IndexOf(s.VisiblePids, id) >= 0;
            if (Array.IndexOf(s.ProtectedPids, id) >= 0 || Array.IndexOf(s.AudioPids, id) >= 0 ||
                Array.IndexOf(s.DecodePids, id) >= 0 || Array.IndexOf(s.EncodePids, id) >= 0 ||
                Array.IndexOf(s.ComputePids, id) >= 0) row.LastMedia = now;
            row.MediaProtected = row.LastMedia >= 0 && now - row.LastMedia is >= 0 and < 12000;
            if (row.Visible || row.RecentForeground || row.RecentFamily || row.MediaProtected || !ActivityCurrent)
                row.ColdSinceMs = row.BusySince = -1;
            row.HeavyBackground = row.BusySince >= 0 && now - row.BusySince >= 10000;
        }
    }

    private static readonly string ConsoleHost = Environment.SystemDirectory + @"\conhost.exe";

    internal bool TryParent(JobRecord row, out JobRecord parent)
    {
        if (row.Parent > 0 && All.TryGetValue(row.Parent, out var value) && value.Birth <= row.Birth && value.Id != row.Id)
        {
            parent = value;
            return true;
        }
        parent = null!;
        return false;
    }

    internal bool IsAncestor(JobRecord candidate, int of)
    {
        if (!All.TryGetValue(of, out var row)) return true;
        for (int depth = 0; depth < 48; depth++)
        {
            if (row.Id == candidate.Id) return true;
            if (!TryParent(row, out var parent)) return false;
            row = parent;
        }
        return true;
    }

    /// <summary>Lazy read-only QoS probe on shell/launcher processes (max once per 10 s per process).</summary>
    internal JobChange ProbeParentPoisonedMask(JobRecord parent, long now)
    {
        if (parent.LastQosProbeMs >= 0 && now - parent.LastQosProbeMs < 10000)
            return parent.ParentPoisonedMask;
        parent.LastQosProbeMs = now;
        string path = parent.ImagePath();
        if (path.Length == 0) { parent.ParentPoisonedMask = JobChange.None; return JobChange.None; }
        JobChange read = JobNative.ReadCurrentQos(parent.Id, parent.Birth, path,
            out uint pri, out uint mem, out uint io, out uint pCtrl, out uint pState);
        JobChange poisoned = JobChange.None;
        if ((read & JobChange.Priority) != 0 && JobSafety.PriorityRank(pri) is >= 0 and < 2) poisoned |= JobChange.Priority;
        if ((read & JobChange.Memory) != 0 && mem < 5) poisoned |= JobChange.Memory;
        if ((read & JobChange.Io) != 0 && io < 2) poisoned |= JobChange.Io;
        if ((read & JobChange.Power) != 0 && (pCtrl & 1) != 0 && (pState & 1) != 0) poisoned |= JobChange.Power;
        parent.ParentPoisonedMask = poisoned;
        return poisoned;
    }
}

internal sealed class JobRecord
{
    internal readonly int Id;
    internal readonly long Birth;
    internal readonly string Name;
    internal readonly bool IsGame, IsPython, Worker, SchedulableName, Player, Protected, GameGuard, IsCompanion;
    internal long Pass, CpuTicks, PrivateBytes, WorkingSetBytes;
    internal long ResidentBytes = -1, ReadBytes = -1, WrittenBytes = -1;
    internal uint Faults;
    internal double FaultsPerSec = double.NaN, NewPagesMiB;
    internal long LastGrowth = -1;
    internal void ObserveMemory(long now, long elapsed, long ram, long reads, long writes, uint faults, bool front)
    {
        bool valid = HasValidCpuDelta && elapsed is >= 100 and <= 7500 && ram >= 0 && ResidentBytes >= 0 &&
            ReadBytes >= 0 && WrittenBytes >= 0 && reads >= ReadBytes && writes >= WrittenBytes && faults >= Faults;
        FaultsPerSec = valid ? (faults - Faults) * 1000d / elapsed : double.NaN;
        // Reject even a low-CPU copy, stale scans, hard faults and bursts of activity.
        // Slow, regular allocation can still be a useful target for future page priority.
        bool quiet = valid && !front && Cores is >= 0 and < .02 && HardFaultsPerSec == 0 &&
            FaultsPerSec <= 512 && reads - ReadBytes <= elapsed * 32 && writes - WrittenBytes <= elapsed * 32 &&
            ram - ResidentBytes <= Math.Max(1024 * 1024, elapsed * 2048);
        if (!quiet)
        {
            ColdSinceMs = -1;
            NewPagesMiB = 0;
            LastGrowth = -1;
        }
        else
        {
            if (ColdSinceMs < 0) { ColdSinceMs = now; NewPagesMiB = 0; LastGrowth = -1; }
            if (ram > ResidentBytes && faults > Faults) LastGrowth = now;
            // A 60 s moving estimate of positive growth, not bytes freed by a hint.
            NewPagesMiB = NewPagesMiB * (1 - elapsed / 60000d) + Math.Max(0, ram - ResidentBytes) / 1048576d;
        }
        ResidentBytes = ram;
        ReadBytes = reads;
        WrittenBytes = writes;
        Faults = faults;
    }
    internal int Parent, HandleCount;
    internal double Cores;
    internal bool HasChildren, LibraryGame, CheckedLibrary, HasValidCpuDelta, BehavioralGame, FirstQosSeen, FirstQosHealthy;
    internal bool Visible, RecentForeground, RecentFamily, MediaProtected, HeavyBackground;
    internal long ForwardedFocus = -1, FamilyFocus = -1;
    internal long LastForeground = -1, LastMedia = -1, BusySince = -1, RetryPackingAfter;
    internal AdjustmentPause? RetryAfterRelease;
    internal uint HardFaults;
    internal double HardFaultsPerSec = double.NaN;
    private bool? nonRenderer;
    private Guid? imageKey;
    internal long ColdSinceMs = -1, HighPrioritySinceMs = -1, LastQosProbeMs = -1, LastPriorityProbeMs = -1;
    internal uint LastPriorityClass;
    internal JobChange ParentPoisonedMask;
    private string? path;
    private long retryPath;

    internal JobRecord(int id, long birth, string name)
    {
        Id = id;
        Birth = birth;
        Name = name;
        IsGame = SceneClassifier.Game(name);
        GameGuard = SceneClassifier.Guarded(name);
        Player = SceneClassifier.IsPlayer(name);
        IsCompanion = JobSafety.IsCompanion(name);
        Protected = IsGame || GameGuard || Player || JobSafety.Protected(name) || JobSafety.IsShell(name);
        IsPython = name.Equals("python.exe", StringComparison.OrdinalIgnoreCase);
        SchedulableName = IsPython || JobSafety.Runtime(name);
        Worker = SchedulableName;
    }

    internal bool VerifiedNonRenderer => nonRenderer ??= JobSafety.NonRenderer(Id, Birth, ImagePath());
    internal Guid ImageKey
    {
        get
        {
            if (imageKey.HasValue) return imageKey.Value;
            string image = ImagePath();
            if (image.Length == 0) return Guid.Empty;
            imageKey = AdaptivePolicy.KeyForPath(image);
            return imageKey.Value;
        }
    }

    internal string ImagePath()
    {
        if (path != null) return path;
        if (Environment.TickCount64 < retryPath) return "";
        string image = JobSafety.ReadPath(Id, Birth);
        if (image.Length > 0) path = image;
        else retryPath = Environment.TickCount64 + 30000;
        return image;
    }
}

/// <summary>Five-minute rolling reference points at 30 s intervals.</summary>
internal sealed partial class PressureWatch
{
    private readonly record struct Reference(long Birth, long Bytes, int Handles, string Name);
    private sealed class Frame
    {
        internal long At = -1;
        internal double Pool;
        internal readonly Dictionary<int, Reference> Rows = new(320);
    }

    private readonly Frame[] frames = new Frame[11];
    private int next;
    private long stored = -1, lastRanked = -1;
    private string ranking = "";
    private readonly (double score, string name, double mib, double handles)[] top = new (double, string, double, double)[3];

    internal PressureWatch()
    {
        for (int i = 0; i < frames.Length; i++) frames[i] = new Frame();
    }

    internal void Update(Sample s, long now, Dictionary<int, JobRecord> all)
    {
        if (stored < 0 || now - stored >= 30000)
        {
            var f = frames[next];
            f.At = stored = now;
            f.Pool = s.Pool;
            f.Rows.Clear();
            foreach (JobRecord r in all.Values)
                f.Rows[r.Id] = new Reference(r.Birth, r.PrivateBytes, r.HandleCount, r.Name);
            next = (next + 1) % frames.Length;
        }
        Frame? baseline = null;
        foreach (Frame f in frames)
        {
            if (f.At >= 0 && now - f.At is >= 10000 and <= 335000 && (baseline == null || f.At < baseline.At)) baseline = f;
        }
        if (baseline == null) return;
        bool pool = now - baseline.At >= 285000 && s.Pool - baseline.Pool >= 384;
        bool commit = MemoryShield.Concern(s.Commit, s.Forecast);
        if (!commit && !pool) { ranking = ""; lastRanked = -1; return; }
        if (!commit && lastRanked >= 0 && now - lastRanked < 5000) { s.GrowthTop = ranking; return; }
        lastRanked = now;
        double rate = 60000d / (now - baseline.At);
        Array.Clear(top);
        foreach (var row in all.Values)
        {
            if (!baseline.Rows.TryGetValue(row.Id, out var prev) || prev.Birth != row.Birth) continue;
            double mib = (row.PrivateBytes - prev.Bytes) / 1048576d * rate;
            double handles = (row.HandleCount - prev.Handles) * rate;
            double score = Math.Max(0, mib) + Math.Max(0, handles) * .125;
            for (int i = 0; i < top.Length; i++)
            {
                if (score <= top[i].score) continue;
                for (int j = top.Length - 1; j > i; j--) top[j] = top[j - 1];
                top[i] = (score, row.Name, mib, handles);
                break;
            }
        }
        ranking = pool ? "非分页池约 5 分钟增加 ≥384 MiB" : MemoryShield.Describe(s.Commit, s.Forecast);
        foreach (var entry in top)
        {
            if (entry.score <= 0) break;
            ranking += $" · {entry.name} {entry.mib:+0.0;-0.0;0} MiB/min，句柄 {entry.handles:+0;-0;0}/min";
        }
        s.GrowthTop = ranking;
    }
}
