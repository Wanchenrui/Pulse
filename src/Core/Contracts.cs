#nullable enable
using System;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Global lock serializing all CreateProcessW / Process.Start calls so temporary inheritable
/// handles in JobKeeper never leak into Studio.Open() (RedirectStandardInput => bInheritHandles=true).
/// </summary>
internal static class ProcessGate
{
    public static readonly object Sync = new();
}

internal enum AuthorityState : byte
{
    Observer = 0,     // Read-only: DryRun, test, or competing Pulse2/PerformanceBar controller active
    Candidate = 1,
    Recovering = 2,   // Executing authorized startup WAL recovery
    Active = 3,       // Full live mutation authority acquired
    Releasing = 4,
    Blocked = 5       // Corrupt/unverifiable WAL; fail-closed read-only
}

internal enum WorkloadClass : byte
{
    Daily = 0,        // InteractiveDev -> Scene "Daily"
    Competitive = 1,  // CompetitiveGame -> Scene "Competitive"
    HeavyGame = 2,    // Interactive3D -> Scene "HeavyGame"
    Media = 3,        // LowLatencyMedia -> Scene "Media"
    Compute = 4,      // ThroughputBatch -> Scene "Compute"
    Idle = 5          // IdleBackground -> Scene "Idle"
}

internal enum ThermalStage : byte
{
    Normal = 0,       // G0: Baseline caps & boost
    Mild = 1,         // G1: Yield background + -200 MHz
    Moderate = 2,     // G2: -400 MHz
    Strong = 3,       // G3: -700 MHz
    Emergency = 4     // G4: Boost disabled (PERFBOOSTMODE = 0) + G3 caps
}

internal enum FrameEvidence : byte
{
    Valid = 0,
    Insufficient = 1,
    DeliveryDelayed = 2,
    EventLoss = 3,
    ForegroundChanged = 4,
    FrameCapTransition = 5,
    SuspectedLoading = 6,
    WindowTruncated = 7
}

internal enum HorizonState : byte
{
    Whisper = 0,      // Hidden (legacy name)
    Capsule = 1,      // Resting miniature HUD
    Clarity = 2,      // Expanded strip
    Blade = 3         // Detailed view
}

internal enum UiCommandKind : byte
{
    None = 0,
    UndoPauseYield = 1,   // Release leases & pause 30 min
    ResumeYield = 2,      // Resume scheduling
    ExemptProcess = 3,    // Add TargetExe (validated against TargetPid/TargetBirth) to session/config exemptions
    TogglePin = 4,        // Pin/unpin Clarity Bar <-> Whisper
    CycleLayout = 5,      // Argument: +1 or -1 (or explicit page 0..2)
    OpenStudio = 6        // Open Web Studio Lab
}

[StructLayout(LayoutKind.Sequential)]
internal struct PlaneHeader
{
    public ulong Generation;
    public ulong ForegroundEpoch;
    public int ForegroundPid;
    public int Reserved;
    public long ForegroundBirth;
    public long SampleQpc;
    public long PublishQpc;
    public uint TopologyEpoch;
    public uint ValidMask;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FastTelemetryPlane
{
    public PlaneHeader Header;
    public int CoreCount;
    public long CoreSampleQpc;
    public fixed float CoreLoads[64];
    public fixed byte CoreEfficiencyClass[64]; // Higher = P-core, Lower = E-core
    public fixed byte CoreParked[64];          // 1 = parked, 0 = active
    public float CpuPct, PCorePct, ECorePct, DpcPct, PeakMHz;
    public float Fps, DesktopFps, Low1Pct, P50Ms, P95Ms, P99Ms, PhiStutter, Hz;
    public int FrameCount, Spikes, PresenterPid, MediaPresenterPid;
    public float MediaFps, MediaP99;
    public ulong MediaChain;
    public fixed int Bins[7];
    public long LastPresentQpc, LastArrivalQpc;
    public ulong DominantSwapChain;
    public byte ForegroundFrames; // 1 = app presents, 0 = compositor/none
    public byte IsLoadingScreen;  // 1 = corroborated loading episode
    public FrameEvidence Evidence;
    public byte Padding0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SensorTelemetryPlane
{
    public PlaneHeader Header;
    public long CpuStamp;
    public long DiskSampleQpc;
    public ulong DiskSampleGeneration;
    public float CpuTemp, CpuPower;
    public float GpuLoad, GpuTemp, GpuPower, GpuMHz, MemMHz, VramUsedGiB, VramTotalGiB, VramTemp, NvEnc, NvDec;
    public float MemoryPct, AvailableGiB, TotalGiB, CommitPct, CommittedGiB, CommitLimitGiB, PoolMiB;
    public float Disk1Temp, Disk2Temp, Disk1ReadMiB, Disk1WriteMiB, Disk2ReadMiB, Disk2WriteMiB;
    public float Disk1Ms, Disk2Ms, Disk1Ops, Disk2Ops, Disk1Queue, Disk2Queue, AvgDiskQueue;
    public float DownKiB, UpKiB, PingMs, ProxyPingMs, VolumePct, AudioPeakPct, BatteryPct;
    public byte Throttled, GpuThrottled, Remote, Locked;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ForegroundPlane
{
    public ulong ForegroundEpoch;
    public nint Hwnd;
    public int Pid;
    public int MonitorIndex;
    public long ProcessBirth;
    public long EventQpc;
    public byte IsFullscreen;
    public byte IsMaximized;
    public byte IsOwnWindow;
    public byte IdentityResolved;
    public byte IsGameCandidate;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BrainTelemetryPlane
{
    public PlaneHeader Header;
    public AuthorityState Authority;
    public WorkloadClass Workload;
    public ThermalStage ThermalStage;
    public byte AlertLevel;
    public byte Paused;
    public byte SpilloverActive;
    public byte GovernorActive;
    public byte Padding0;
    public int PackingCount, PendingCount, VerifiedBlocks;
    public byte Verifying, WaitingBaseline;
    public int ActiveLeases, HealedCount, AntiHijackCount, ShieldedCount, TrimmedCount;
    public int GovernorRatePct; // 35..100 (100 = uncapped)
    public int PCoreCapMHz, ECoreCapMHz;
    public float CommitVelocityPctPerSec, ForecastTo95Sec, MaxUtilityRisk, SprtLogLambda;
    public int TopTargetPid;
    public long TopTargetBirth;
    public fixed char TopTargetName[48];
    public fixed char StatusShort[32];
}

[StructLayout(LayoutKind.Sequential)]
internal struct FrameBlock
{
    public long BlockId, StartQpc, EndQpc;
    public ulong ForegroundEpoch, LeaseEpoch, SwapChain;
    public long Birth;
    public int Pid, FrameCount, Exceedances;
    public double Slowest1PctMeanMs, PhiBlock;
    public FrameEvidence Evidence;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct UiCommand
{
    public ulong RequestId;
    public ulong ForegroundEpoch;
    public UiCommandKind Kind;
    public int Argument;
    public int TargetPid;
    public long TargetBirth;
    public fixed char TargetExe[64];
}
