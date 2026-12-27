#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

[Flags]
internal enum JobChange : byte
{
    None = 0, Priority = 1, CpuSets = 2, Power = 4, Memory = 8, Io = 16,
    All = Priority | CpuSets | Power | Memory | Io
}

[Flags]
internal enum LeaseKind : byte
{
    None = 0, Packing = 1, AntiHijack = 2, MemoryShield = 4, QosHeal = 8, Spillover = 16
}

internal enum JobResult { Ok, Gone, Manual, Retry }

/// <summary>
/// Unified LeaseStore v3 lease record storing 3-value (Original, PreviousApplied, Intended)
/// state and PendingMask independently for every property on a single (Pid, Birth).
/// </summary>
internal sealed class JobLease
{
    internal int Pid;
    internal long Birth;
    internal string Path = "", Name = "";
    internal LeaseKind Kind = LeaseKind.Packing;
    internal JobChange OwnedMask, PendingMask, PreviousAppliedMask, Applied;

    // Convenience alias kept aligned with OwnedMask for Batch.cs / handoff checks.
    internal JobChange Flags { get => OwnedMask; set => OwnedMask = value; }

    internal uint OriginalPriority = 0x20, PreviousPriority = 0x20, IntendedPriority = 0x4000;
    internal uint OriginalMemory = 5, PreviousMemory = 5, IntendedMemory = 2;
    internal uint OriginalIo = 2, PreviousIo = 2, IntendedIo = 1; // IoPriority=1 (Low), NEVER 0 (VeryLow)!
    internal uint OriginalPowerCtrl, OriginalPowerState;
    internal uint PreviousPowerCtrl, PreviousPowerState;
    internal uint IntendedPowerCtrl = 1, IntendedPowerState = 1;
    internal uint[] OriginalCpuSets = Array.Empty<uint>();
    internal uint[] PreviousCpuSets = Array.Empty<uint>();
    internal uint[] IntendedCpuSets = Array.Empty<uint>();

    internal uint[] CpuSets { get => IntendedCpuSets; set => IntendedCpuSets = value; }

    internal long Start, LastBusy;
    internal bool Releasing, PendingAcquisition;

    internal bool IsOurs(uint current, uint intended, uint previous, JobChange flag) =>
        current == intended || ((PendingMask & flag) != 0 && (PreviousAppliedMask & flag) != 0 && current == previous);

    internal bool IsOurPower(uint ctrl, uint state) =>
        (ctrl == IntendedPowerCtrl && state == IntendedPowerState)
        || ((PendingMask & JobChange.Power) != 0 && (PreviousAppliedMask & JobChange.Power) != 0
            && ctrl == PreviousPowerCtrl && state == PreviousPowerState);

    internal bool IsOurCpuSets(ReadOnlySpan<uint> currentSorted) =>
        currentSorted.SequenceEqual(IntendedCpuSets)
        || ((PendingMask & JobChange.CpuSets) != 0 && (PreviousAppliedMask & JobChange.CpuSets) != 0
            && currentSorted.SequenceEqual(PreviousCpuSets));

    internal bool Valid(bool legacyExempt = false)
    {
        if (Pid <= 0 || Pid == Environment.ProcessId || Birth <= 0) return false;
        if (Path.Length is < 4 or > 1024 || !System.IO.Path.IsPathFullyQualified(Path) || Path.Contains("..", StringComparison.Ordinal))
            return false;
        string leaf = System.IO.Path.GetFileName(Path);
        if (!legacyExempt && (JobSafety.Protected(leaf) || JobSafety.IsShell(leaf) || SceneClassifier.Game(leaf) || SceneClassifier.Guarded(leaf)))
            return false;
        if ((OwnedMask & ~JobChange.All) != 0 || (PendingMask & ~JobChange.All) != 0
            || (PreviousAppliedMask & ~JobChange.All) != 0 || OwnedMask == 0)
            return false;
        if (JobSafety.PriorityRank(OriginalPriority) < 0 || JobSafety.PriorityRank(PreviousPriority) < 0 || JobSafety.PriorityRank(IntendedPriority) < 0)
            return false;
        if (OriginalMemory > 5 || PreviousMemory > 5 || IntendedMemory > 5) return false;
        if (OriginalIo > 3 || PreviousIo > 3 || IntendedIo > 3) return false;
        if (OriginalCpuSets.Length > 64 || PreviousCpuSets.Length > 64 || IntendedCpuSets.Length > 64) return false;
        if ((OwnedMask & JobChange.CpuSets) != 0 && IntendedCpuSets.Length == 0) return false;
        // Strict packing leases must never target IoPriority=0 (VeryLow NTFS inversion risk).
        if ((Kind & LeaseKind.Packing) != 0 && (OwnedMask & JobChange.Io) != 0 && IntendedIo == 0) return false;
        return true;
    }

    internal static uint[] SortedCopy(uint[] ids)
    {
        if (ids.Length == 0) return Array.Empty<uint>();
        uint[] copy = new uint[ids.Length];
        Array.Copy(ids, copy, ids.Length);
        Array.Sort(copy);
        return copy;
    }
}

/// <summary>
/// Windows scheduling hints with IoPriority=1 (Low, never 0 VeryLow), CoreIndex-grouped
/// hybrid topology, minimal per-property access masks, and 3-value WAL-safe restore/retarget.
/// </summary>
internal static unsafe class JobNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Throttle { internal uint Version, Control, State; }

    [DllImport("kernel32.dll")] private static extern int GetProcessDefaultCpuSets(nint handle, uint* ids, uint cap, out uint needed);
    [DllImport("kernel32.dll")] private static extern int SetProcessDefaultCpuSets(nint handle, uint* ids, uint count);
    [DllImport("kernel32.dll")] private static extern int GetProcessAffinityMask(nint handle, out nuint processMask, out nuint systemMask);
    [DllImport("kernel32.dll")] private static extern uint GetPriorityClass(nint process);
    [DllImport("kernel32.dll")] private static extern int SetPriorityClass(nint process, uint level);
    [DllImport("kernel32.dll")] private static extern int GetProcessInformation(nint process, int key, void* data, uint bytes);
    [DllImport("kernel32.dll")] private static extern int SetProcessInformation(nint process, int key, void* data, uint bytes);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint process, int key, void* data, uint bytes, uint* returned);
    [DllImport("ntdll.dll")] private static extern int NtSetInformationProcess(nint process, int key, uint* data, uint bytes);

    private const int IoPriorityKey = 33, ProcessMemoryPriorityKey = 0, ProcessPowerThrottlingKey = 4, PowerThrottlingStateKey = 77;
    internal const uint BelowNormal = 0x4000;
    internal const uint Normal = 0x20;
    internal const uint YieldedIo = 1;      // IoPriorityLow — NEVER 0 (VeryLow) to prevent NTFS lock priority inversion!
    internal const uint DefaultIo = 2;      // IoPriorityNormal
    internal const uint YieldedMemory = 2;  // Packing memory priority
    internal const uint ShieldMemory = 3;   // A single reversible Medium page priority hint on a genuinely idle target.
    internal const uint DefaultMemory = 5;  // Normal memory priority

    private static readonly JobChange[] properties = { JobChange.Priority, JobChange.CpuSets, JobChange.Power, JobChange.Memory, JobChange.Io };

    internal static uint[] EfficiencySets() => EfficiencySets(out _);

    internal static uint[] EfficiencySets(out ulong efficiencyMask)
    {
        efficiencyMask = 0;
        var topo = OsCapabilities.Current.Topology;
        if (!topo.HasHeterogeneousCores || topo.ECoreSets.Length == 0) return Array.Empty<uint>();
        foreach (var e in topo.Entries)
        {
            if (e.EfficiencyClass < topo.MaxEfficiencyClass && e.LogicalIndex < 64)
                efficiencyMask |= 1UL << e.LogicalIndex;
        }
        return JobLease.SortedCopy(topo.ECoreSets);
    }

    internal static uint[] SpilloverSets(out ulong spilloverMask)
    {
        spilloverMask = 0;
        var topo = OsCapabilities.Current.Topology;
        if (!topo.HasHeterogeneousCores || topo.SpilloverSets.Length == 0) return Array.Empty<uint>();
        var set = new System.Collections.Generic.HashSet<uint>(topo.SpilloverSets);
        foreach (var e in topo.Entries)
        {
            if (set.Contains(e.CpuSetId) && e.LogicalIndex < 64)
                spilloverMask |= 1UL << e.LogicalIndex;
        }
        return JobLease.SortedCopy(topo.SpilloverSets);
    }

    private static uint WriteRightsFor(JobChange key) => key switch
    {
        JobChange.CpuSets => JobSafety.AccessSetCpuSets, // 0x3000
        JobChange.Io => JobSafety.AccessSetIo,           // 0x1600
        _ => JobSafety.AccessSetInfo                     // 0x1200 (Priority, Memory, Power)
    };

    private static bool ReadPower(nint h, out uint ctrl, out uint state, int pid, long birth, string path)
    {
        ctrl = state = 0;
        Throttle t = new() { Version = 1 };
        if (GetProcessInformation(h, ProcessPowerThrottlingKey, &t, 12) != 0 && t.Version == 1)
        {
            ctrl = t.Control;
            state = t.State;
            return true;
        }
        uint size = 0;
        if (NtQueryInformationProcess(h, PowerThrottlingStateKey, &t, 12, &size) == 0 && size == 12 && t.Version == 1)
        {
            ctrl = t.Control;
            state = t.State;
            return true;
        }
        // Win10 19045 may require PROCESS_QUERY_INFORMATION (0x0400) for NT class 77.
        if (JobSafety.OpenVerified(pid, birth, path, JobSafety.AccessReadQuery, out nint qr) == JobResult.Ok)
        {
            try
            {
                t = new Throttle { Version = 1 };
                if (NtQueryInformationProcess(qr, PowerThrottlingStateKey, &t, 12, &size) == 0 && size == 12 && t.Version == 1)
                {
                    ctrl = t.Control;
                    state = t.State;
                    return true;
                }
            }
            finally { JobSafety.CloseHandle(qr); }
        }
        return false;
    }

    internal static JobChange ReadCurrentQos(
        int pid, long birth, string path,
        out uint priority, out uint mem, out uint io, out uint powerCtrl, out uint powerState)
    {
        priority = mem = io = powerCtrl = powerState = 0;
        JobChange ok = JobChange.None;
        if (JobSafety.OpenVerified(pid, birth, path, JobSafety.AccessReadQuery, out nint h) != JobResult.Ok) return ok;
        try
        {
            uint p = GetPriorityClass(h);
            if (p != 0) { priority = p; ok |= JobChange.Priority; }
            uint m = 0;
            if (GetProcessInformation(h, ProcessMemoryPriorityKey, &m, 4) != 0) { mem = m; ok |= JobChange.Memory; }
            uint ioVal = 0;
            if (NtQueryInformationProcess(h, IoPriorityKey, &ioVal, 4, null) == 0) { io = ioVal; ok |= JobChange.Io; }
            if (ReadPower(h, out uint pc, out uint ps, pid, birth, path)) { powerCtrl = pc; powerState = ps; ok |= JobChange.Power; }
            return ok;
        }
        finally { JobSafety.CloseHandle(h); }
    }

    private enum PropState { Original, Ours, Custom, Failure }

    private static PropState Query(nint h, JobLease l, JobChange key)
    {
        uint v = 0;
        switch (key)
        {
            case JobChange.Priority:
                v = GetPriorityClass(h);
                if (v == 0) return PropState.Failure;
                if (l.IsOurs(v, l.IntendedPriority, l.PreviousPriority, key)) return PropState.Ours;
                return v == l.OriginalPriority ? PropState.Original : PropState.Custom;
            case JobChange.CpuSets:
                uint* ids = stackalloc uint[64];
                if (GetProcessDefaultCpuSets(h, ids, 64, out uint n) == 0 || n > 64) return PropState.Failure;
                var actual = new Span<uint>(ids, (int)n);
                actual.Sort();
                if (l.IsOurCpuSets(actual)) return PropState.Ours;
                return actual.SequenceEqual(l.OriginalCpuSets) ? PropState.Original : PropState.Custom;
            case JobChange.Power:
                if (!ReadPower(h, out uint pc, out uint ps, l.Pid, l.Birth, l.Path)) return PropState.Failure;
                if (l.IsOurPower(pc, ps)) return PropState.Ours;
                return pc == l.OriginalPowerCtrl && ps == l.OriginalPowerState ? PropState.Original : PropState.Custom;
            case JobChange.Memory:
                if (GetProcessInformation(h, ProcessMemoryPriorityKey, &v, 4) == 0) return PropState.Failure;
                if (l.IsOurs(v, l.IntendedMemory, l.PreviousMemory, key)) return PropState.Ours;
                return v == l.OriginalMemory ? PropState.Original : PropState.Custom;
            case JobChange.Io:
                if (NtQueryInformationProcess(h, IoPriorityKey, &v, 4, null) != 0) return PropState.Failure;
                if (l.IsOurs(v, l.IntendedIo, l.PreviousIo, key)) return PropState.Ours;
                return v == l.OriginalIo ? PropState.Original : PropState.Custom;
            default: return PropState.Failure;
        }
    }

    private static bool Set(nint h, JobLease l, JobChange key, bool release)
    {
        uint v;
        switch (key)
        {
            case JobChange.Priority:
                return SetPriorityClass(h, release ? l.OriginalPriority : l.IntendedPriority) != 0;
            case JobChange.CpuSets:
                uint[] target = release ? l.OriginalCpuSets : l.IntendedCpuSets;
                if (target.Length == 0) return SetProcessDefaultCpuSets(h, null, 0) != 0;
                fixed (uint* p = target) return SetProcessDefaultCpuSets(h, p, (uint)target.Length) != 0;
            case JobChange.Power:
                Throttle t = new()
                {
                    Version = 1,
                    Control = release ? l.OriginalPowerCtrl : l.IntendedPowerCtrl,
                    State = release ? l.OriginalPowerState : l.IntendedPowerState
                };
                return SetProcessInformation(h, ProcessPowerThrottlingKey, &t, 12) != 0;
            case JobChange.Memory:
                v = release ? l.OriginalMemory : l.IntendedMemory;
                return SetProcessInformation(h, ProcessMemoryPriorityKey, &v, 4) != 0;
            case JobChange.Io:
                v = release ? l.OriginalIo : l.IntendedIo;
                return NtSetInformationProcess(h, IoPriorityKey, &v, 4) == 0;
            default: return false;
        }
    }

    private static PropState Verify(nint h, JobLease l, JobChange key, PropState expected)
    {
        var state = Query(h, l, key);
        if (key != JobChange.Power || state == expected || state == PropState.Custom) return state;
        long start = Stopwatch.GetTimestamp();
        SpinWait wait = new();
        do
        {
            wait.SpinOnce();
            state = Query(h, l, key);
        }
        while (state != expected && state != PropState.Custom && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 40);
        return state;
    }

    /// <summary>Prepare a strict E-core packing lease with IoPriority=1 (Low, never 0 VeryLow).</summary>
    internal static JobLease? Prepare(JobRecord row, uint[] ids, long now, bool softOnly = false)
    {
        uint[] sorted = softOnly ? [] : JobLease.SortedCopy(ids);
        var l = new JobLease
        {
            Pid = row.Id,
            Birth = row.Birth,
            Path = row.ImagePath(),
            Name = row.Name,
            Kind = LeaseKind.Packing,
            Start = now,
            LastBusy = now,
            OriginalPriority = Normal,
            PreviousPriority = Normal,
            IntendedPriority = BelowNormal,
            OriginalMemory = DefaultMemory,
            PreviousMemory = DefaultMemory,
            IntendedMemory = YieldedMemory,
            OriginalIo = DefaultIo,
            PreviousIo = DefaultIo,
            IntendedIo = YieldedIo,
            OriginalPowerCtrl = 0,
            OriginalPowerState = 0,
            PreviousPowerCtrl = 0,
            PreviousPowerState = 0,
            IntendedPowerCtrl = 1,
            IntendedPowerState = 1,
            OriginalCpuSets = Array.Empty<uint>(),
            PreviousCpuSets = Array.Empty<uint>(),
            IntendedCpuSets = sorted,
            OwnedMask = JobChange.Priority
        };
        if (JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, JobSafety.AccessReadQuery, out nint h) != JobResult.Ok) return null;
        try
        {
            if (GetProcessAffinityMask(h, out nuint mine, out nuint all) == 0 || mine != all || mine == 0
                || Query(h, l, JobChange.Priority) != PropState.Original
                || !VerifyExactCpuSets(h, [])) return null;
            if (softOnly)
            {
                l.PendingMask = JobChange.Priority;
                return l;
            }
            if (sorted.Length > 0) l.OwnedMask |= JobChange.CpuSets;
            foreach (var key in properties)
            {
                if (key is JobChange.Priority or JobChange.CpuSets) continue;
                var state = Query(h, l, key);
                if (state == PropState.Original) l.OwnedMask |= key;
                else if (state != PropState.Failure) return null;
            }
            l.PendingMask = l.OwnedMask;
            return l;
        }
        finally { JobSafety.CloseHandle(h); }
    }

    internal static JobResult Apply(JobLease l, int expectedForeground, bool requireNotForeground = true)
    {
        if (!l.Valid()) return JobResult.Gone;
        if (expectedForeground <= 0 || requireNotForeground == (expectedForeground == l.Pid)
            || SceneClassifier.Foreground() != expectedForeground) return JobResult.Manual;
        if (!JobSafety.AllowedImage(l.Path) || !JobSafety.NonRenderer(l.Pid, l.Birth, l.Path)) return JobResult.Manual;

        foreach (var key in properties)
        {
            if ((l.OwnedMask & key) == 0) continue;
            uint rights = WriteRightsFor(key);
            var open = JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, rights, out nint h);
            if (open != JobResult.Ok) return open;
            try
            {
                if (key == JobChange.CpuSets && (l.Kind & LeaseKind.Packing) != 0)
                {
                    // GetProcessAffinityMask requires PROCESS_QUERY_INFORMATION (0x0400); check on a separate read handle
                    // so the mutation handle stays strictly minimal AccessSetCpuSets (0x3000).
                    if (JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, JobSafety.AccessReadQuery, out nint qr) != JobResult.Ok)
                        return JobResult.Retry;
                    try
                    {
                        if (GetProcessAffinityMask(qr, out nuint mine, out nuint all) == 0 || mine != all || mine == 0)
                            return JobResult.Manual;
                    }
                    finally { JobSafety.CloseHandle(qr); }
                }
                var pre = Query(h, l, key);
                // A matching value that arrived before our first write belongs to the user/app.
                // Never claim it and restore over it on release.
                if (pre == PropState.Ours && (l.Applied & key) != 0) continue;
                if (pre != PropState.Original) return JobResult.Manual;

                // Recheck at the write boundary, including the foreground-only QoS repair path.
                if (SceneClassifier.Foreground() != expectedForeground) return JobResult.Manual;
                bool set = Set(h, l, key, false);
                if (set) l.Applied |= key;
                var observed = set ? Verify(h, l, key, PropState.Ours) : Query(h, l, key);
                if (observed == PropState.Ours)
                {
                    CommitApplied(l, key);
                    continue;
                }
                if (!set && observed == PropState.Original && key is JobChange.Power or JobChange.Memory or JobChange.Io)
                {
                    l.OwnedMask &= ~key;
                    l.PreviousAppliedMask &= ~key;
                    l.PendingMask &= ~key;
                    continue;
                }
                return JobResult.Retry;
            }
            finally { JobSafety.CloseHandle(h); }
        }
        return l.OwnedMask != 0 ? JobResult.Ok : JobResult.Manual;
    }

    private static void CommitApplied(JobLease l, JobChange key)
    {
        switch (key)
        {
            case JobChange.Priority: l.PreviousPriority = l.IntendedPriority; break;
            case JobChange.Memory: l.PreviousMemory = l.IntendedMemory; break;
            case JobChange.Io: l.PreviousIo = l.IntendedIo; break;
            case JobChange.Power:
                l.PreviousPowerCtrl = l.IntendedPowerCtrl;
                l.PreviousPowerState = l.IntendedPowerState;
                break;
            case JobChange.CpuSets:
                l.PreviousCpuSets = l.IntendedCpuSets;
                break;
        }
        l.PreviousAppliedMask |= key;
        l.PendingMask &= ~key;
    }

    private static bool VerifyExactCpuSets(nint h, ReadOnlySpan<uint> expectedSorted)
    {
        uint* ids = stackalloc uint[64];
        if (GetProcessDefaultCpuSets(h, ids, 64, out uint n) == 0 || n > 64) return false;
        var actual = new Span<uint>(ids, (int)n);
        actual.Sort();
        return actual.SequenceEqual(expectedSorted);
    }

    /// <summary>3-value WAL-safe retarget of CpuSets (Spillover enter/retract). Strictly verifies exact IntendedCpuSets.</summary>
    internal static JobResult RetargetCpuSets(JobLease l, uint[] newTargetSets, Func<bool> checkpoint) =>
        RetargetCpuSets(l, newTargetSets, checkpoint, out _);

    internal static JobResult RetargetCpuSets(JobLease l, uint[] newTargetSets, Func<bool> checkpoint, out bool attemptedSet)
    {
        attemptedSet = false;
        if (!l.Valid() || l.Releasing || l.PendingAcquisition || newTargetSets.Length == 0 ||
            (l.OwnedMask & JobChange.CpuSets) == 0 || !JobSafety.AllowedImage(l.Path) ||
            !JobSafety.NonRenderer(l.Pid, l.Birth, l.Path)) return JobResult.Manual;
        int foreground = SceneClassifier.Foreground();
        if (foreground <= 0 || foreground == l.Pid) return JobResult.Manual;
        // Verify the last applied state before changing Intended. A user who restored the
        // original CPU sets must keep them, even when an empty set was the original baseline.
        var previous = Inspect(l);
        if (previous != JobResult.Ok) return previous;
        uint[] sorted = JobLease.SortedCopy(newTargetSets);
        if (sorted.AsSpan().SequenceEqual(l.IntendedCpuSets) && (l.PendingMask & JobChange.CpuSets) == 0)
            return JobResult.Ok;

        uint[] oldIntended = l.IntendedCpuSets;
        JobChange oldPending = l.PendingMask;
        l.IntendedCpuSets = sorted;
        l.PendingMask |= JobChange.CpuSets;
        if (!checkpoint())
        {
            l.IntendedCpuSets = oldIntended;
            l.PendingMask = oldPending;
            return JobResult.Retry;
        }

        var open = JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, JobSafety.AccessSetCpuSets, out nint h);
        if (open != JobResult.Ok) return open;
        try
        {
            var cur = Query(h, l, JobChange.CpuSets);
            if (cur is PropState.Custom or PropState.Original || foreground != SceneClassifier.Foreground())
                return JobResult.Manual;
            if (cur == PropState.Failure) return JobResult.Retry;
            attemptedSet = true;
            if (!Set(h, l, JobChange.CpuSets, false)) return JobResult.Retry;
            // Must verify EXACTLY sorted == IntendedCpuSets (never accepting stale PreviousCpuSets!).
            if (!VerifyExactCpuSets(h, sorted)) return JobResult.Retry;
            CommitApplied(l, JobChange.CpuSets);
            return checkpoint() ? JobResult.Ok : JobResult.Retry;
        }
        finally { JobSafety.CloseHandle(h); }
    }

    internal static JobResult Inspect(JobLease l)
    {
        if (!l.Valid()) return JobResult.Gone;
        var result = JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, JobSafety.AccessReadQuery, out nint h);
        if (result != JobResult.Ok) return result;
        try
        {
            if ((l.Kind & LeaseKind.Packing) != 0)
            {
                if (GetProcessAffinityMask(h, out nuint mine, out nuint all) == 0) return JobResult.Retry;
                if (mine != all) return JobResult.Manual;
            }
            foreach (var key in properties)
            {
                if ((l.OwnedMask & key) == 0) continue;
                var v = Query(h, l, key);
                if (v == PropState.Failure) return JobResult.Retry;
                if (v != PropState.Ours) return JobResult.Manual;
            }
            return JobResult.Ok;
        }
        finally { JobSafety.CloseHandle(h); }
    }

    internal static JobResult Restore(JobLease l)
    {
        if (!l.Valid()) return JobResult.Gone;
        JobChange unresolved = JobChange.None;
        bool retry = false;
        JobChange mask = l.OwnedMask | l.PendingMask;
        foreach (var key in properties)
        {
            if ((mask & key) == 0) continue;
            var open = JobSafety.OpenVerified(l.Pid, l.Birth, l.Path, WriteRightsFor(key), out nint h);
            if (open == JobResult.Gone) return JobResult.Gone;
            if (open == JobResult.Manual) continue;
            if (open != JobResult.Ok) { retry = true; unresolved |= key; continue; }
            try
            {
                var state = Query(h, l, key);
                if (state == PropState.Failure ||
                    (state == PropState.Ours && (!Set(h, l, key, true) || Verify(h, l, key, PropState.Original) != PropState.Original)))
                {
                    retry = true;
                    unresolved |= key;
                }
                // Original = already rolled back. Custom = later user/app modification wins.
            }
            finally { JobSafety.CloseHandle(h); }
        }
        l.PendingMask &= unresolved;
        if (retry) l.OwnedMask = unresolved;
        return retry ? JobResult.Retry : JobResult.Ok;
    }

}
