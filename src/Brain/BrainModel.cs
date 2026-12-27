#nullable enable
using System;

namespace Pulse;

partial class Sample
{
    public string Scene = "Daily", SceneName = "日常办公", SceneReason = "", BrainStatus = "正在识别", BrainDetail = "";
    public string TopCpu = "", GrowthTop = "", Target = "";
    public int ThermalGrade, Leases, Workers, BrainAlert, EfficiencyCores;
    public long ProcessScanStamp;
    public double WorkerCores = double.NaN, WorkerMiB = double.NaN, TopCpuPct = double.NaN;
    public bool GamePresent, GameForeground, Paused, InvalidContext;
    internal FrameEvidence Evidence;
    internal long FrameSampleQpc, FramePublishQpc;
    internal bool ComparableFrames => !InvalidContext && !Locked && !IsLoadingScreen && ForegroundFrames
        && FrameCount >= 20 && Evidence == FrameEvidence.Valid && double.IsFinite(Low) && Low > 0;

    // Pulse 3.1 AetherBrain telemetry fields (Contract §3)
    public int HealedCount, AntiHijackCount, ShieldedCount, TrimmedCount, GovernorRatePct = 100, PCoreCapMHz, ECoreCapMHz;
    public bool SpilloverActive, GovernorActive, Verifying, WaitingBaseline;
    public int PackingCount, PendingCount, VerifiedBlocks;
    public double BatchRisk;
    public double CommitVelocity = double.NaN, SprtLambda = 0;
    public string Authority = "Observer";

    // One activity snapshot. PID lists are short-lived inputs and never written to history or Studio.
    internal int[] AudioPids = [], DecodePids = [], EncodePids = [], ComputePids = [], VisiblePids = [], ProtectedPids = [];
    internal bool MediaPlayback, MediaForeground, SecondaryPresenterVerified, HardwareNoise, AudioGlitch;
    internal long ActivityStamp; // Environment.TickCount64, zero = no usable attribution.
    internal bool ActivityFresh(long now) => ActivityStamp > 0 && now - ActivityStamp is >= 0 and <= 4000;
    public string LearningStage = "观察中", LearningReason = "", LearningTarget = "", LearningOutcome = "";
    public string LearningTargetId = ""; // Opaque per-episode UI handle. Never a PID, path or long-lived identifier.
    public int LearnedWindows, NegativeFeedback;
}

/// <summary>Each switch controls its built-in policy. No automatic system changes by default.</summary>
public sealed class BrainConfig
{
    public bool DryRun { get; set; } = true;
    public bool Games { get; set; } = true;
    public bool Media { get; set; } = true;
    public bool Daily { get; set; } = true;
    public bool Learning { get; set; } = true;
    public bool Thermal { get; set; } = true;
    public bool QosHealer { get; set; } = true;
    public bool AntiHijack { get; set; } = true;
    public bool MemoryShield { get; set; } = true;
    // Accept old layouts without ever re-enabling irreversible working-set eviction.
    public bool GentleTrim { get => false; set { } }
    public bool Spillover { get; set; } = true;
    public bool JobGovernor { get; set; } = true;
    // A job's CPU limit can be removed but membership lasts until process exit. Legacy true is insufficient.
    public bool AllowJobAssignment { get; set; }
    public string[] Whitelist { get; set; } = Array.Empty<string>();
    public BrainRule[] Rules { get; set; } = Array.Empty<BrainRule>();
}

public sealed class BrainRule
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool DryRun { get; set; } = true;
    // Any, Daily, Competitive, HeavyGame, Media, Compute. Never execute custom rules on the lock screen.
    public string Scene { get; set; } = "Any";
    // low and forecast trigger below their threshold, all other metrics above.
    public string Metric { get; set; } = "cpuTemp";
    public double Threshold { get; set; } = 82;
    public int Seconds { get; set; } = 5;
    // alert, yield or cool. "cool" can request G2+, never bypass the hardware guard.
    public string Action { get; set; } = "alert";
    public double Release { get; set; } = 74;
    public int ReleaseSeconds { get; set; } = 30;
}

public sealed class DecisionTrace
{
    public DateTimeOffset Time { get; set; }
    public string Rule { get; set; } = "";
    public string Scene { get; set; } = "";
    public string Action { get; set; } = "";
    public string Result { get; set; } = "";
    public string Target { get; set; } = "";  // Executable name only. Never log an image path or a window title.
    public int Count { get; set; }
    public bool DryRun { get; set; }
    public string[] Evidence { get; set; } = Array.Empty<string>();
    public TracePoint? Before { get; set; }
    public TracePoint? After { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FeedbackReplay? Replay { get; set; }
}

// Numeric-only payload saved on explicit feedback. No process identities, wall
// timestamps or sampled titles. Empty gap arrays mean the source was unavailable.
public sealed class FeedbackReplay
{
    public int Version { get; set; }
    public int[][] Points { get; set; } = [];
    public int[] MediaGap { get; set; } = [];
    public int[] ForegroundGap { get; set; } = [];
    public string MediaNote { get; set; } = "";
    public string ForegroundNote { get; set; } = "";
}

public sealed class TracePoint
{
    public double? Low { get; set; }
    public double? P99 { get; set; }
    public double? CpuTemp { get; set; }
    public double? Dpc { get; set; }
}
