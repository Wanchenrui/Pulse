#nullable enable
using System;
using System.Runtime.InteropServices;

namespace Pulse;

// Independent of the current-session process graph. No handles to other processes,
// no identities retained. The caller controls the cadence of this console-only read.
internal sealed unsafe class CommitAccounts
{
    private const int CapacityLimit = 16 * 1024 * 1024;
    private const double MiB = 1048576d;
    private const uint Page = 4096;
    private readonly object gate = new();
    private MachineCharge? previous;
    private long sampled = -1;

    // https://learn.microsoft.com/windows/win32/api/psapi/ns-psapi-performance_information
    [StructLayout(LayoutKind.Sequential)]
    internal struct Public
    {
        internal uint Size;
        internal nuint Commit, Limit, Peak, Physical, Available, Cache, Kernel, Paged, Nonpaged, PageSize;
        internal uint Handles, Processes, Threads;
    }

    // Windows x64 SYSTEM_PERFORMANCE_INFORMATION and SYSTEM_PROCESS_INFORMATION.
    // https://github.com/winsiderss/systeminformer/blob/master/phnt/include/ntexapi.h
    // Keep extra space to detect an unrecognized longer performance record.
    [StructLayout(LayoutKind.Explicit, Size = 512)]
    internal struct Extended
    {
        [FieldOffset(44)] internal uint Available;
        [FieldOffset(48)] internal uint Commit;
        [FieldOffset(52)] internal uint Limit;
        [FieldOffset(56)] internal uint Peak;
        [FieldOffset(112)] internal uint Paged;
        [FieldOffset(116)] internal uint Nonpaged;
        [FieldOffset(336)] internal ulong Shared;
        [FieldOffset(352)] internal ulong Pfn;
        [FieldOffset(360)] internal ulong SystemPageTables;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Process
    {
        [FieldOffset(0)] internal uint Next;
        [FieldOffset(4)] internal uint Threads;
        [FieldOffset(8)] internal long ResidentPrivate;
        [FieldOffset(56)] internal ushort NameBytes;
        [FieldOffset(58)] internal ushort MaxNameBytes;
        [FieldOffset(64)] internal char* Name;
        [FieldOffset(80)] internal nuint Pid;
        [FieldOffset(100)] internal uint Session;
        [FieldOffset(144)] internal ulong WorkingSet;
        [FieldOffset(184)] internal ulong PagefileUsage;
        [FieldOffset(200)] internal ulong PrivateBytes;
    }

    [DllImport("psapi.dll", ExactSpelling = true)]
    private static extern int GetPerformanceInfo(out Public result, uint size);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(int kind, void* buffer, uint bytes, out uint returned);

    internal readonly record struct Totals(int Count, ulong Private, ulong SessionZero, ulong Resident, ulong? Wsl);

    internal static Totals? Sum(byte* data, uint length, nuint self)
    {
        if (data == null || length > CapacityLimit || self == 0) return null;
        ulong all = 0, services = 0, resident = 0, wsl = 0;
        int count = 0;
        bool seenSelf = false, seenIdle = false, knownWsl = true;
        for (uint at = 0; ; )
        {
            uint left = length - at;
            if (left < sizeof(Process)) return null;
            var row = (Process*)(data + at);
            uint span = row->Next == 0 ? left : row->Next;
            if (span > left || span < sizeof(Process) || (row->Next & 7) != 0 ||
                row->Threads > (span - sizeof(Process)) / 80) return null;
            if (row->Pid == 0)
            {
                if (seenIdle) return null;
                seenIdle = true;
            }
            else
            {
                // Despite its native field name, PrivatePageCount is a byte
                // count on this ABI. PagefileUsage here is not disk occupancy.
                ulong charge = row->PrivateBytes;
                if (row->PagefileUsage != charge || charge % Page != 0 ||
                    row->ResidentPrivate < 0 || (ulong)row->ResidentPrivate > row->WorkingSet ||
                    (ulong)row->ResidentPrivate % Page != 0 || charge > ulong.MaxValue - all ||
                    (ulong)row->ResidentPrivate > ulong.MaxValue - resident) return null;
                count++;
                seenSelf |= row->Pid == self;
                all += charge;
                resident += (ulong)row->ResidentPrivate;
                if (row->Session == 0)
                {
                    services += charge;
                    const string name = "vmmemWSL";
                    if (row->NameBytes == 0 || (row->NameBytes & 1) != 0 ||
                        row->NameBytes > row->MaxNameBytes || row->NameBytes > span ||
                        (byte*)row->Name < data + at + sizeof(Process) ||
                        (byte*)row->Name > data + at + span - row->NameBytes)
                        knownWsl = false;
                    else if (row->NameBytes == 2 * name.Length &&
                        new ReadOnlySpan<char>(row->Name, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
                        wsl += charge;
                }
            }
            if (row->Next == 0) break;
            at += row->Next;
        }
        return seenSelf && seenIdle ? new Totals(count, all, services, resident, knownWsl ? wsl : null) : null;
    }

    private static bool Valid(in Public p) => p.PageSize == Page && p.Physical > 0 && p.Available <= p.Physical &&
        p.Commit > 0 && p.Commit <= p.Limit && p.Processes > 0 && p.Limit <= ulong.MaxValue / Page;

    private static bool Pools(in Public p) => p.Paged > 0 && p.Nonpaged > 0 && p.Paged <= p.Commit &&
        p.Nonpaged <= p.Physical && p.Kernel == p.Paged + p.Nonpaged;

    private static bool Verified(in Public p, in Extended n, uint bytes, int build)
    {
        // The tail is version dependent. Public PSAPI values remain usable
        // when a new Windows build changes the native layout or hides fields.
        bool layout = build is 22000 or 22621 or 22631 ? bytes == 344 :
            build is 26100 or 26200 or 26300 && bytes == 376;
        return layout && Pools(p) && n.Limit == p.Limit && n.Peak == p.Peak &&
            n.Commit > 0 && n.Commit <= n.Limit && n.Available <= p.Physical &&
            Math.Abs((double)p.Commit - n.Commit) <= 16384 && Math.Abs((double)p.Available - n.Available) <= 16384 &&
            Math.Abs((double)p.Paged - n.Paged) < 1024 && Math.Abs((double)p.Nonpaged - n.Nonpaged) < 1024;
    }

    internal static MachineCharge? Describe(in Public first, in Public last, in Extended a, in Extended b,
        uint bytesA, uint bytesB, int build, in Totals sums, long time)
    {
        if (!Valid(first) || !Valid(last) || first.Physical != last.Physical || sums.Count <= 0 ||
            sums.Count + 1L < Math.Min(first.Processes, last.Processes) ||
            sums.Count + 1L > Math.Max(first.Processes, last.Processes) ||
            sums.Private > Math.Max((ulong)first.Limit, (ulong)last.Limit) * Page ||
            sums.Resident > (ulong)last.Physical * Page) return null;
        const double unit = Page / MiB;
        double lo = Math.Min((double)first.Commit, last.Commit), hi = Math.Max((double)first.Commit, last.Commit);
        MachineCharge c = new()
        {
            Time = time, Processes = sums.Count, PrivateMiB = sums.Private / MiB,
            SessionZeroMiB = sums.SessionZero / MiB, ResidentMiB = sums.Resident / MiB,
            WslMiB = sums.Wsl.HasValue ? sums.Wsl.Value / MiB : double.NaN,
            TotalMiB = last.Commit * unit
        };
        if (Pools(last))
        {
            c.PagedMiB = last.Paged * unit;
            c.NonpagedMiB = last.Nonpaged * unit;
        }
        if (bytesA == bytesB && Verified(first, a, bytesA, build) && Verified(last, b, bytesB, build))
        {
            lo = Math.Min(lo, Math.Min(a.Commit, b.Commit));
            hi = Math.Max(hi, Math.Max(a.Commit, b.Commit));
            if (a.Shared > 0 && b.Shared > 0 && a.Shared <= a.Commit && b.Shared <= b.Commit)
                c.SharedMiB = b.Shared * unit;
            if (bytesB == 376)
            {
                if (a.Pfn > 0 && b.Pfn > 0 && a.Pfn <= first.Physical && b.Pfn <= last.Physical)
                    c.PfnMiB = b.Pfn * unit;
                if (a.SystemPageTables > 0 && b.SystemPageTables > 0 &&
                    a.SystemPageTables <= a.Commit && b.SystemPageTables <= b.Commit)
                    c.PageTableMiB = b.SystemPageTables * unit;
            }
        }
        // Endpoint variation is observable. It cannot bound every change
        // within the read. Never allocate the residual to a component.
        c.DriftMiB = (hi - lo) * unit;
        double gap = c.TotalMiB - c.PrivateMiB;
        if (first.Limit == last.Limit && c.DriftMiB <= 64 && gap > c.DriftMiB)
            c.GapMiB = gap;
        return c;
    }

    internal MachineCharge? Capture()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
        lock (gate)
        {
            try
            {
                long now = Environment.TickCount64;
                if (sampled >= 0 && now - sampled is >= 0 and < 1500) return previous;
                sampled = now;
                previous = null;
                int capacity = 1280 * 1024;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    byte* data = (byte*)NativeMemory.Alloc((nuint)capacity);
                    uint needed;
                    try
                    {
                        if (GetPerformanceInfo(out var first, (uint)sizeof(Public)) == 0) return null;
                        Extended a = default, b = default;
                        if (NtQuerySystemInformation(2, &a, (uint)sizeof(Extended), out uint na) != 0) na = 0;
                        int status = NtQuerySystemInformation(5, data, (uint)capacity, out needed);
                        if (status == 0)
                        {
                            if (NtQuerySystemInformation(2, &b, (uint)sizeof(Extended), out uint nb) != 0) nb = 0;
                            if (GetPerformanceInfo(out var last, (uint)sizeof(Public)) == 0 || needed > capacity)
                                return null;
                            long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            var totals = Sum(data, needed, (nuint)Environment.ProcessId);
                            return previous = totals.HasValue ? Describe(first, last, a, b, na, nb,
                                Environment.OSVersion.Version.Build, totals.Value, time) : null;
                        }
                        if (status != unchecked((int)0xc0000004) || needed > CapacityLimit) return null;
                    }
                    finally
                    {
                        new Span<byte>(data, capacity).Clear();
                        NativeMemory.Free(data);
                    }
                    if (capacity == CapacityLimit || attempt == 2) return null;
                    capacity = Math.Min(CapacityLimit, Math.Max((int)needed, capacity) + 256 * 1024);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OutOfMemoryException)
            { return null; }
            return null;
        }
    }
}
