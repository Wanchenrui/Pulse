#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Pulse;

internal readonly record struct CpuSetEntry(
    uint CpuSetId,
    byte LogicalIndex,
    byte CoreIndex,
    byte EfficiencyClass,
    bool Parked);

internal sealed class TopologySnapshot
{
    public uint TopologyEpoch { get; }
    public CpuSetEntry[] Entries { get; }
    public byte[] CoreEfficiencyClass { get; }
    public byte[] CoreParked { get; }
    public uint[] ECoreSets { get; }
    public uint[] PCoreSets { get; }
    public uint[] SpilloverSets { get; }
    public byte MaxEfficiencyClass { get; }
    public byte MinEfficiencyClass { get; }
    public bool HasHeterogeneousCores { get; }
    public int LogicalProcessorCount { get; }
    public int PhysicalPCoreCount { get; }
    public int PhysicalECoreCount { get; }

    internal TopologySnapshot(uint epoch, CpuSetEntry[] entries)
    {
        TopologyEpoch = epoch;
        Entries = entries.OrderBy(e => e.LogicalIndex).ToArray();
        LogicalProcessorCount = Math.Min(64, Entries.Length);
        CoreEfficiencyClass = new byte[64];
        CoreParked = new byte[64];
        if (Entries.Length == 0)
        {
            ECoreSets = [];
            PCoreSets = [];
            SpilloverSets = [];
            return;
        }

        byte minEff = byte.MaxValue, maxEff = 0;
        foreach (var e in Entries)
        {
            if (e.LogicalIndex < 64)
            {
                CoreEfficiencyClass[e.LogicalIndex] = e.EfficiencyClass;
                CoreParked[e.LogicalIndex] = e.Parked ? (byte)1 : (byte)0;
            }
            if (e.EfficiencyClass < minEff) minEff = e.EfficiencyClass;
            if (e.EfficiencyClass > maxEff) maxEff = e.EfficiencyClass;
        }

        MinEfficiencyClass = minEff;
        MaxEfficiencyClass = maxEff;
        HasHeterogeneousCores = maxEff > minEff;

        if (!HasHeterogeneousCores)
        {
            ECoreSets = [];
            PCoreSets = Entries.Select(e => e.CpuSetId).ToArray();
            SpilloverSets = [];
            PhysicalPCoreCount = Entries.Select(e => e.CoreIndex).Distinct().Count();
            PhysicalECoreCount = 0;
            return;
        }

        var eEntries = Entries.Where(e => e.EfficiencyClass < maxEff).ToArray();
        var pEntries = Entries.Where(e => e.EfficiencyClass == maxEff).ToArray();
        ECoreSets = eEntries.Select(e => e.CpuSetId).ToArray();
        PCoreSets = pEntries.Select(e => e.CpuSetId).ToArray();
        PhysicalECoreCount = eEntries.Select(e => e.CoreIndex).Distinct().Count();
        PhysicalPCoreCount = pEntries.Select(e => e.CoreIndex).Distinct().Count();

        // Top 2 physical P-cores by CoreIndex (e.g., 4 SMT LPs 12..15 on i7-14700KF)
        var spilloverCores = pEntries
            .Select(e => e.CoreIndex)
            .Distinct()
            .OrderByDescending(c => c)
            .Take(2)
            .ToHashSet();
        SpilloverSets = eEntries
            .Concat(pEntries.Where(e => spilloverCores.Contains(e.CoreIndex)))
            .Select(e => e.CpuSetId)
            .ToArray();
    }
}

internal sealed class OsCapabilities
{
    const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    const uint TIMER_ALL_ACCESS = 0x001F0003;
    const uint ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RtlOsVersionInfoW
    {
        public uint OsVersionInfoSize;
        public uint MajorVersion;
        public uint MinorVersion;
        public uint BuildNumber;
        public uint PlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string CsdVersion;
    }

    [DllImport("ntdll.dll")]
    static extern int RtlGetVersion(ref RtlOsVersionInfoW versionInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern unsafe bool GetSystemCpuSetInformation(byte* information, uint bufferLength, out uint returnedLength, nint process, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint handle);

    static readonly Lazy<OsCapabilities> LazyCurrent = new(Probe);
    public static OsCapabilities Current => LazyCurrent.Value;

    public int BuildNumber { get; }
    public bool IsWin11 => BuildNumber >= 22000;
    public bool SupportsSystemBackdrop => BuildNumber >= 22621;
    public bool SupportsCornerPreference => BuildNumber >= 22000;
    public bool SupportsHighResWaitableTimer { get; }
    public TopologySnapshot Topology { get; }
    public bool HasHeterogeneousCores => Topology.HasHeterogeneousCores;
    public int LogicalProcessorCount => Topology.LogicalProcessorCount;
    public int PhysicalPCoreCount => Topology.PhysicalPCoreCount;
    public int PhysicalECoreCount => Topology.PhysicalECoreCount;

    readonly object parkLock = new();
    byte[] rawCpuSetBuffer = new byte[4096];

    OsCapabilities(int buildNumber, bool highResTimer, TopologySnapshot topology)
    {
        BuildNumber = buildNumber;
        SupportsHighResWaitableTimer = highResTimer;
        Topology = topology;
    }

    static OsCapabilities Probe()
    {
        int build = ProbeBuildNumber();
        bool highRes = ProbeHighResTimer();
        var entries = QueryCpuSets(null);
        if (entries.Length == 0)
        {
            int count = Math.Clamp(Environment.ProcessorCount, 1, 64);
            entries = new CpuSetEntry[count];
            for (int i = 0; i < count; i++)
                entries[i] = new CpuSetEntry(0, (byte)i, (byte)i, 0, false);
        }
        return new OsCapabilities(build, highRes, new TopologySnapshot(1, entries));
    }

    static int ProbeBuildNumber()
    {
        try
        {
            var info = new RtlOsVersionInfoW { OsVersionInfoSize = (uint)Marshal.SizeOf<RtlOsVersionInfoW>() };
            if (RtlGetVersion(ref info) == 0 && info.BuildNumber > 0)
                return (int)info.BuildNumber;
        }
        catch { }
        return Environment.OSVersion.Version.Build;
    }

    static bool ProbeHighResTimer()
    {
        try
        {
            nint h = CreateWaitableTimerExW(0, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (h != 0)
            {
                CloseHandle(h);
                return true;
            }
        }
        catch { }
        return false;
    }

    static unsafe CpuSetEntry[] QueryCpuSets(byte[]? reusableBuffer)
    {
        uint needed = 0;
        byte[] buf = reusableBuffer ?? new byte[2048];
        try
        {
            if (buf.Length == 0) buf = new byte[2048];
            bool ok;
            fixed (byte* p = buf)
            {
                ok = GetSystemCpuSetInformation(p, (uint)buf.Length, out needed, 0, 0);
            }
            if (!ok)
            {
                if ((uint)Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER || needed == 0 || needed > 1048576)
                    return [];
                buf = new byte[needed];
                fixed (byte* p = buf)
                {
                    ok = GetSystemCpuSetInformation(p, (uint)buf.Length, out needed, 0, 0);
                }
            }
            if (!ok || needed == 0) return [];

            var list = new List<CpuSetEntry>(64);
            fixed (byte* p = buf)
            {
                uint offset = 0;
                while (offset + 20 <= needed)
                {
                    uint size = *(uint*)(p + offset);
                    if (size < 20 || offset + size > needed) break;
                    int type = *(int*)(p + offset + 4);
                    if (type == 0) // CpuSetInformation
                    {
                        uint id = *(uint*)(p + offset + 8);
                        ushort group = *(ushort*)(p + offset + 12);
                        if (group == 0) // Single processor group (<= 64 LPs)
                        {
                            byte lp = *(p + offset + 14);
                            byte core = *(p + offset + 15);
                            byte eff = *(p + offset + 18);
                            byte flags = *(p + offset + 19);
                            if (lp < 64)
                                list.Add(new CpuSetEntry(id, lp, core, eff, (flags & 1) != 0));
                        }
                    }
                    offset += size;
                }
            }
            return list.Count > 0 ? list.ToArray() : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Zero-steady-state-allocation refresh of per-LP efficiency class and live parked flags.
    /// Safe to invoke from the 100 ms fast sampler or 1 Hz sampler.
    /// </summary>
    public unsafe bool ReadLiveCoreStates(Span<byte> efficiencyClass, Span<byte> parked, out int coreCount)
    {
        coreCount = Topology.LogicalProcessorCount;
        Topology.CoreEfficiencyClass.AsSpan(0, Math.Min(64, efficiencyClass.Length)).CopyTo(efficiencyClass);
        lock (parkLock)
        {
            uint needed = 0;
            bool ok;
            fixed (byte* p = rawCpuSetBuffer)
            {
                ok = GetSystemCpuSetInformation(p, (uint)rawCpuSetBuffer.Length, out needed, 0, 0);
            }
            if (!ok && (uint)Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER && needed > 0 && needed <= 1048576)
            {
                rawCpuSetBuffer = new byte[needed];
                fixed (byte* p = rawCpuSetBuffer)
                {
                    ok = GetSystemCpuSetInformation(p, (uint)rawCpuSetBuffer.Length, out needed, 0, 0);
                }
            }
            if (!ok || needed == 0)
            {
                Topology.CoreParked.AsSpan(0, Math.Min(64, parked.Length)).CopyTo(parked);
                return false;
            }
            int seen = 0;
            parked.Slice(0, Math.Min(64, parked.Length)).Clear();
            fixed (byte* p = rawCpuSetBuffer)
            {
                uint offset = 0;
                while (offset + 20 <= needed)
                {
                    uint size = *(uint*)(p + offset);
                    if (size < 20 || offset + size > needed) break;
                    if (*(int*)(p + offset + 4) == 0)
                    {
                        ushort group = *(ushort*)(p + offset + 12);
                        if (group == 0)
                        {
                            byte lp = *(p + offset + 14);
                            byte eff = *(p + offset + 18);
                            byte flags = *(p + offset + 19);
                            if (lp < 64)
                            {
                                if (lp < efficiencyClass.Length) efficiencyClass[lp] = eff;
                                if (lp < parked.Length) parked[lp] = (flags & 1) != 0 ? (byte)1 : (byte)0;
                                if (lp + 1 > seen) seen = lp + 1;
                            }
                        }
                    }
                    offset += size;
                }
            }
            if (seen > 0) coreCount = seen;
            return true;
        }
    }
}
